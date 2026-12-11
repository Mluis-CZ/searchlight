using Searchlight.Core.Models;
using Searchlight.Core.Preview;
using Searchlight.App.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace Searchlight.App;

/// <summary>
/// Gallery view: the results as tiles. Small 3D models are drawn in each tile (still, and turning
/// only under the pointer or when selected), photos show a small decoded picture, other files
/// their icon. Only tiles on screen load (GridView virtualises), at most two files at a time.
/// </summary>
public sealed partial class MainWindow
{
    private bool _isGalleryView;
    private bool _galleryInitialized;
    private ModelPeekView? _spinningTile;
    private readonly SemaphoreSlim _galleryLoads = new(2);
    private readonly Dictionary<string, MeshData> _galleryMeshes = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<string> _galleryMeshOrder = new();
    private const int GalleryMeshCacheSize = 40;

    private void InitializeGalleryView()
    {
        if (_galleryInitialized)
        {
            return;
        }
        _galleryInitialized = true;
        SetGalleryView(string.Equals(_settingsService.Current.ResultsView, "Gallery", StringComparison.OrdinalIgnoreCase), save: false);
    }

    private void ViewToggle_Click(object sender, RoutedEventArgs e)
    {
        SetGalleryView(sender is FrameworkElement { Tag: "Gallery" }, save: true);
    }

    private void SetGalleryView(bool gallery, bool save)
    {
        _isGalleryView = gallery;
        ListViewToggle.IsChecked = !gallery;
        GalleryViewToggle.IsChecked = gallery;
        ResultsListView.Visibility = gallery ? Visibility.Collapsed : Visibility.Visible;
        GalleryGridView.Visibility = gallery ? Visibility.Visible : Visibility.Collapsed;
        if (!gallery)
        {
            StopTileSpin();
        }
        ScrollSelectedIntoView();
        if (save)
        {
            _settingsService.Current.ResultsView = gallery ? "Gallery" : "List";
            _settingsService.Save();
        }
    }

    private ItemsWrapGrid? _galleryWrap;

    private void GalleryWrapGrid_Loaded(object sender, RoutedEventArgs e)
    {
        _galleryWrap = sender as ItemsWrapGrid;
        ResizeGalleryTiles();
    }

    private void GalleryGridView_SizeChanged(object sender, SizeChangedEventArgs e) => ResizeGalleryTiles();

    private void ResizeGalleryTiles()
    {
        if (_galleryWrap is null)
        {
            return;
        }
        var inner = GalleryGridView.ActualWidth - GalleryGridView.Padding.Left - GalleryGridView.Padding.Right - 12; // scrollbar
        if (inner <= 0)
        {
            return;
        }
        var (_, width, height) = GalleryLayout.TileSize(inner);
        if (Math.Abs(_galleryWrap.ItemWidth - width) > 0.5 || Math.Abs(_galleryWrap.ItemHeight - height) > 0.5)
        {
            _galleryWrap.ItemWidth = width;
            _galleryWrap.ItemHeight = height;
        }
    }

    /// <summary>The visible results view (list or gallery), for focus, scrolling and key routing.</summary>
    private ListViewBase ActiveResultsView => _isGalleryView ? GalleryGridView : ResultsListView;

    private async void GalleryGridView_ContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.ItemContainer?.ContentTemplateRoot is not Grid root
            || root.FindName("TileModel") is not ModelPeekView model
            || root.FindName("TilePicture") is not Image picture
            || root.FindName("TileIcon") is not Image icon)
        {
            return;
        }

        if (args.InRecycleQueue || args.Item is not SearchResult result)
        {
            args.ItemContainer.Tag = null;
            if (ReferenceEquals(_spinningTile, model))
            {
                StopTileSpin();
            }
            model.Clear();
            model.Visibility = Visibility.Collapsed;
            picture.Source = null;
            picture.Visibility = Visibility.Collapsed;
            icon.Source = null;
            icon.Visibility = Visibility.Visible;
            return;
        }

        var path = result.FullPath;
        args.ItemContainer.Tag = path;
        if (root.FindName("TileName") is TextBlock name)
        {
            ApplyNameHighlight(name, result.Name, ViewModel.Query);
        }
        if (root.FindName("TileFavoriteBadge") is UIElement favorite)
        {
            favorite.Visibility = ViewModel.IsFavorite(result) ? Visibility.Visible : Visibility.Collapsed;
        }
        model.Clear();
        model.Visibility = Visibility.Collapsed;
        picture.Source = null;
        picture.Visibility = Visibility.Collapsed;
        icon.Visibility = Visibility.Visible;
        icon.Source = ShellThumbnailService.TryGetCachedIcon(path, result.Extension, result.IsDirectory, 48);
        if (icon.Source is null)
        {
            var resolved = await ShellThumbnailService.ResolveIconAsync(path, result.Extension, result.IsDirectory, pixelSize: 48);
            if (IsStillShowing(args.ItemContainer, path))
            {
                icon.Source = resolved;
            }
        }

        var kind = result.PeekKind;
        if (kind == PeekKind.None || kind == PeekKind.Pdf && result.Size > GalleryMaxPdfBytes)
        {
            return; // other types (and very large PDFs) keep their icon
        }
        // Network files load only when thumbnails may be read from shares (same rule as the list)
        if (path.StartsWith(@"\\", StringComparison.Ordinal)
            && !string.Equals(_settingsService.Current.ThumbnailMode, "LiveAll", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        string key = path + "|" + result.ModifiedUtc?.Ticks + "|" + result.Size;
        if (kind == PeekKind.Model && _galleryMeshes.TryGetValue(key, out var cachedMesh))
        {
            ShowTileModel(model, icon, cachedMesh, args.ItemContainer);
            return;
        }
        if (kind == PeekKind.Pdf && _galleryPages.TryGetValue(key, out var cachedPage))
        {
            ShowTilePicture(picture, icon, cachedPage, wholePage: true);
            return;
        }

        await _galleryLoads.WaitAsync();
        try
        {
            if (!IsStillShowing(args.ItemContainer, path))
            {
                return; // scrolled away while waiting
            }
            if (kind == PeekKind.Model)
            {
                var mesh = await ReadMeshAsync(result, CancellationToken.None);
                RememberTileMesh(key, mesh);
                if (IsStillShowing(args.ItemContainer, path))
                {
                    ShowTileModel(model, icon, mesh, args.ItemContainer);
                }
            }
            else if (kind == PeekKind.Pdf)
            {
                // First page, rendered small; cached so scrolling back is instant
                var page = (ImageSource)(await RenderPdfFirstPageAsync(path, CancellationToken.None, width: 360, maxBytes: GalleryMaxPdfBytes)).Visual;
                RememberTilePage(key, page);
                if (IsStillShowing(args.ItemContainer, path))
                {
                    ShowTilePicture(picture, icon, page, wholePage: true);
                }
            }
            else
            {
                var image = kind switch
                {
                    PeekKind.Svg => await DecodeSvgAsync(path, CancellationToken.None, width: 330),
                    PeekKind.Dxf => await DrawDxfAsync(path, CancellationToken.None, width: 330),
                    PeekKind.Video => (ImageSource)(await VideoFrameAsync(path, CancellationToken.None, size: 330)).Visual,
                    _ => await DecodeImageAsync(path, PeekSupport.MaxImageBytes, CancellationToken.None, decodeWidth: 330)
                };
                if (IsStillShowing(args.ItemContainer, path))
                {
                    ShowTilePicture(picture, icon, image);
                }
            }
        }
        catch (Exception ex)
        {
            // The tile keeps its icon; the peek / full preview still explain what is wrong
            App.Log.Write(Microsoft.Extensions.Logging.LogLevel.Debug, "Gallery", $"Tile load failed for {path}: {ex.Message}");
        }
        finally
        {
            _galleryLoads.Release();
        }
    }

    private const long GalleryMaxPdfBytes = 40L * 1024 * 1024;
    private readonly Dictionary<string, ImageSource> _galleryPages = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<string> _galleryPageOrder = new();

    private static void ShowTilePicture(Image picture, Image icon, ImageSource source, bool wholePage = false)
    {
        // Photos fill the tile; a PDF page is shown whole so the title block isn't cut off
        picture.Stretch = wholePage ? Stretch.Uniform : Stretch.UniformToFill;
        picture.Margin = new Thickness(wholePage ? 8 : 0);
        picture.Source = source;
        picture.Visibility = Visibility.Visible;
        icon.Visibility = Visibility.Collapsed;
    }

    private void RememberTilePage(string key, ImageSource page)
    {
        if (_galleryPages.ContainsKey(key))
        {
            return;
        }
        _galleryPages[key] = page;
        _galleryPageOrder.Enqueue(key);
        while (_galleryPageOrder.Count > 60)
        {
            _galleryPages.Remove(_galleryPageOrder.Dequeue());
        }
    }

    private static bool IsStillShowing(SelectorItem? container, string path) =>
        container is not null && string.Equals(container.Tag as string, path, StringComparison.OrdinalIgnoreCase);

    private void ShowTileModel(ModelPeekView model, Image icon, MeshData mesh, SelectorItem container)
    {
        model.Visibility = Visibility.Visible;
        icon.Visibility = Visibility.Collapsed;
        model.Show(mesh);
        if (container.IsSelected)
        {
            SpinTile(model);
        }
    }

    private void RememberTileMesh(string key, MeshData mesh)
    {
        if (_galleryMeshes.ContainsKey(key))
        {
            return;
        }
        _galleryMeshes[key] = mesh;
        _galleryMeshOrder.Enqueue(key);
        while (_galleryMeshOrder.Count > GalleryMeshCacheSize)
        {
            _galleryMeshes.Remove(_galleryMeshOrder.Dequeue());
        }
    }

    // ---- One tile turns at a time: the one under the pointer, else the selected one ----

    private void GalleryTile_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (sender is Grid tile && tile.FindName("TileModel") is ModelPeekView { HasModel: true } model)
        {
            SpinTile(model);
        }
    }

    private void GalleryTile_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (sender is Grid tile && tile.FindName("TileModel") is ModelPeekView model && ReferenceEquals(_spinningTile, model))
        {
            StopTileSpin();
            SpinSelectedTile();
        }
    }

    private void GalleryGridView_SelectionChanged(object sender, SelectionChangedEventArgs e) => SpinSelectedTile();

    private void SpinSelectedTile()
    {
        if (!_isGalleryView || ViewModel.SelectedResult is not { } selected
            || GalleryGridView.ContainerFromItem(selected) is not GridViewItem { ContentTemplateRoot: Grid root }
            || root.FindName("TileModel") is not ModelPeekView { HasModel: true } model)
        {
            StopTileSpin();
            return;
        }
        SpinTile(model);
    }

    private void SpinTile(ModelPeekView model)
    {
        if (ReferenceEquals(_spinningTile, model))
        {
            return;
        }
        StopTileSpin();
        _spinningTile = model;
        model.SetSpinning(true);
    }

    private void StopTileSpin()
    {
        _spinningTile?.SetSpinning(false);
        _spinningTile = null;
    }
}
