using System.Diagnostics;
using Searchlight.App.Services;
using Windows.Graphics;
using Searchlight.Core.Localization;
using Searchlight.Core.Models;
using Searchlight.Core.Preview;
using Searchlight.Core.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;

namespace Searchlight.App;

/// <summary>
/// Quick peek: small 3D models (STL, GLB, glTF, OBJ, PLY, 3MF) drawn by a native composition scene
/// (no browser), photos, SVG, a video frame and the first page of PDFs.
/// A flyout from the result row (eye button or Space) for a one-off look; its pin docks it as a
/// left side panel that follows the selection. Files are read only on a background thread, and
/// only when they are small enough (size comes from the index, before the file is opened).
/// </summary>
public sealed partial class MainWindow
{
    internal const double PeekPanelWidth = 360;

    private bool _isPeekPinned;
    private bool _pinPeekWhenFlyoutCloses;
    private SearchResult? _peekResult;
    private CancellationTokenSource? _peekCts;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _peekFollowTimer;
    private bool _peekFollowHooked;
    private readonly Dictionary<string, PeekContent> _peekCache = new(StringComparer.OrdinalIgnoreCase);
    private SearchResult? _peekFollowTarget; // what the pinned panel should show next (results, Recent or Favourites)
    private SearchResult? _peekShown;        // what the pinned panel shows (a shortcut, not its target)

    /// <summary>One place a peek is drawn: the flyout or the pinned panel.</summary>
    private sealed record PeekSurface(ModelPeekView View, Image Picture, ProgressRing Progress, TextBlock Message, TextBlock? Hint, Image? Icon = null, FontIcon? Glyph = null);

    /// <summary>What was drawn (MeshData or ImageSource) plus facts only the content knows (pages, pixels).</summary>
    private sealed record PeekContent(object Visual, IReadOnlyList<(string Label, string Value)> Facts);

    private PeekSurface FlyoutSurface => new(PeekFlyoutView, PeekFlyoutImage, PeekFlyoutProgress, PeekFlyoutMessage, PeekFlyoutHint);
    private PeekSurface PanelSurface => new(PeekPanelView, PeekPanelImage, PeekPanelProgress, PeekPanelMessage, null, PeekPanelIcon, PeekPanelGlyph);
    private readonly Queue<string> _peekCacheOrder = new();

    private double PeekExtraDips => _isPeekPinned ? PeekPanelWidth : 0.0;

    private void PeekRowButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: SearchResult result } button)
        {
            ViewModel.SelectedResult = result;
            OpenPeek(result, button);
        }
    }

    /// <summary>Space in the results list: toggle the peek for the selected row.</summary>
    private bool TryTogglePeekFromKeyboard()
    {
        var result = ViewModel.SelectedResult;
        if (result is null || !result.CanPeek)
        {
            return false;
        }
        if (PeekFlyout.IsOpen)
        {
            PeekFlyout.Hide();
            return true;
        }
        if (_isPeekPinned)
        {
            LoadPeek(result, PanelSurface, allowNetwork: true);
            return true;
        }
        var container = ActiveResultsView.ContainerFromItem(result) as FrameworkElement;
        var anchor = container is null ? null : FindDescendant<Button>(container, "PeekRowButton");
        OpenPeek(result, anchor ?? container ?? PeekFlyoutAnchor);
        return true;
    }

    private void OpenPeek(SearchResult result, FrameworkElement anchor)
    {
        if (_isPeekPinned)
        {
            ShowPeekInPanel(result, allowNetwork: true);
            return;
        }
        PeekFlyoutTitle.Text = result.Name;
        PeekFlyoutInfo.Text = DescribeForPeek(result);
        PeekFlyout.ShowAt(anchor, new FlyoutShowOptions { Placement = FlyoutPlacementMode.LeftEdgeAlignedTop });
        LoadPeek(result, FlyoutSurface, allowNetwork: true);
    }

    private void PeekFlyout_Closed(object sender, object e)
    {
        if (_pinPeekWhenFlyoutCloses)
        {
            // Only now: resizing the window under an open flyout broke later menus
            _pinPeekWhenFlyoutCloses = false;
            SetPeekPinned(true);
            return;
        }
        if (!_isPeekPinned)
        {
            _peekCts?.Cancel();
            ClearSurface(FlyoutSurface);
        }
    }

    private void PeekPinButton_Click(object sender, RoutedEventArgs e)
    {
        _pinPeekWhenFlyoutCloses = true;
        PeekFlyout.Hide();
    }

    private void PeekUnpinButton_Click(object sender, RoutedEventArgs e) => SetPeekPinned(false);

    private void PeekFullPreviewButton_Click(object sender, RoutedEventArgs e)
    {
        var result = _peekResult ?? ViewModel.SelectedResult;
        PeekFlyout.Hide();
        if (result is not null)
        {
            ShowPreview(result);
        }
    }

    /// <summary>Close the flyout before anything moves or hides the window.</summary>
    private void ClosePeekFlyout()
    {
        _pinPeekWhenFlyoutCloses = false;
        if (PeekFlyout.IsOpen)
        {
            PeekFlyout.Hide();
        }
    }

    private void TogglePeekPanelButton_Click(object sender, RoutedEventArgs e)
    {
        ClosePeekFlyout();
        SetPeekPinned(!_isPeekPinned);
    }

    private Microsoft.UI.Xaml.Media.Animation.Storyboard? _peekPanelStoryboard;

    private void SetPeekPinned(bool pinned)
    {
        if (_isPeekPinned == pinned)
        {
            return;
        }
        _isPeekPinned = pinned;
        ClearSurface(FlyoutSurface);
        if (!pinned)
        {
            _panelModel?.Hide();
        }
        SetToggleLook(TogglePeekPanelButton, pinned);
        ToolTipService.SetToolTip(TogglePeekPanelButton, Loc.T(pinned ? "Close the preview panel (Ctrl + Shift + B)" : "Open the preview panel (Ctrl + Shift + B)"));
        _peekPanelStoryboard?.Stop();
        if (pinned)
        {
            HookPeekFollow();
            if (!_isLauncherVisible || !AnimatePeekWindowTransition(opening: true))
            {
                PeekPanelColumn.Width = new GridLength(PeekPanelWidth);
                PeekSidePanel.Visibility = Visibility.Visible;
                ApplyPeekPanelLayout();
                if (_isLauncherVisible)
                {
                    AnimatePeekPanel(opening: true, done: null); // the window keeps its size: fade in
                }
            }
            UpdateBandCorners();
            if ((_peekResult ?? _peekShown ?? ViewModel.SelectedResult ?? ViewModel.SelectedRecentFile) is { } current)
            {
                _peekShown = null;
                ShowPeekInPanel(current, allowNetwork: true);
            }
            else
            {
                ShowPeekInPanel(null, allowNetwork: false);
            }
        }
        else
        {
            _peekCts?.Cancel();
            _peekFollowTimer?.Stop();
            void Collapse()
            {
                ClearSurface(PanelSurface);
                _peekShown = null;
                PeekSidePanel.Visibility = Visibility.Collapsed;
                PeekPanelColumn.Width = new GridLength(0);
            }
            if (_isLauncherVisible && AnimatePeekWindowTransition(opening: false, collapse: Collapse))
            {
                return;
            }
            if (_isLauncherVisible)
            {
                AnimatePeekPanel(opening: false, done: () =>
                {
                    if (!_isPeekPinned)
                    {
                        Collapse();
                        ApplyPeekPanelLayout();
                    }
                });
                return;
            }
            Collapse();
            ApplyPeekPanelLayout();
        }
    }

    /// <summary>
    /// The mirror of the Settings panel reveal (AnimateCompanionWindowTransition): the window's LEFT edge
    /// moves out and uncovers the panel, which is already drawn. Only DWM moves (window position and a
    /// window region) animate, so nothing is drawn late. The one step a left panel adds: the results move
    /// to the right inside the window. That is done while they are hidden by the region, by shifting the
    /// whole page with a render transform in the same frame the window moves.
    /// Returns false when the window keeps its size (standard frame); the caller then fades the panel.
    /// </summary>
    private bool AnimatePeekWindowTransition(bool opening, Action? collapse = null)
    {
        StopWindowBoundsAnimation();
        var mode = ViewModel.CurrentPresentationMode;
        var start = new RectInt32(_appWindow.Position.X, _appWindow.Position.Y, _appWindow.Size.Width, _appWindow.Size.Height);
        var end = ComputeTargetWindowRect(mode, _isCompanionOpen ? 330.0 : 0.0);
        var wide = opening ? end : start;
        var narrow = opening ? start : end;
        int panelPx = wide.Width - narrow.Width;
        if (panelPx <= 0 || end.Height != start.Height)
        {
            return false;
        }
        double dipsPerPx = 96.0 / Math.Max(96u, GetDpiForWindow(_hwnd));
        double panelDips = panelPx * dipsPerPx;
        double durationMs = !Motion.Enabled ? 0.001 : opening ? 220.0 : 170.0;
        int cornerDiameter = (int)Math.Round(16 * (GetDpiForWindow(_hwnd) / 96.0));
        var shift = RootGridTranslateTransform;

        // Where the results sit on screen at the start and the end (they move, like the Settings reveal)
        int contentFrom = opening ? start.X : start.X + panelPx;
        int contentTo = opening ? end.X + panelPx : end.X;

        PeekSidePanel.Opacity = 1;
        if (PeekSidePanel.RenderTransform is TranslateTransform slide)
        {
            slide.X = 0;
        }
        // Results and Settings keep their width the whole time
        MainColumn.Width = new GridLength(Math.Max(1.0, MainColumn.ActualWidth));
        if (!opening)
        {
            RootGrid.Width = wide.Width * dipsPerPx; // until the window has shrunk (see the settle frames)
            RootGrid.HorizontalAlignment = HorizontalAlignment.Left;
        }

        void SetRegion(int left, int right) =>
            SetWindowRgn(_hwnd, CreateRoundRectRgn(left, 0, right + 1, wide.Height + 1, cornerDiameter, cornerDiameter), true);

        int warmupFrames = 0;
        if (opening)
        {
            // Lay out the panel to the left of the results, but push the whole page left by the panel
            // width so nothing on screen changes; the window grows to the right, hidden by the region.
            // The page gets the wide width right away: the window's own size reaches XAML a frame
            // or two late, and laying out the panel in the old width clipped the page.
            RootGrid.Width = wide.Width * dipsPerPx;
            RootGrid.HorizontalAlignment = HorizontalAlignment.Left;
            PeekPanelColumn.Width = new GridLength(PeekPanelWidth);
            PeekSidePanel.Visibility = Visibility.Visible;
            shift.X = -panelDips;
            RootGrid.UpdateLayout();
            SetRegion(0, narrow.Width);
            SetWindowPos(_hwnd, 0, start.X, start.Y, wide.Width, wide.Height, SWP_NOZORDER | SWP_NOACTIVATE);
            warmupFrames = 3; // let XAML lay out and present the wide layout
        }

        Stopwatch? sw = null;
        bool switched = !opening; // closing starts already in the "page at its place" state
        int settleFrames = -1;
        bool closingSwitch = false;

        _windowBoundsAnimationHandler = (_, _) =>
        {
            if (warmupFrames-- > 0)
            {
                return;
            }
            if (closingSwitch)
            {
                closingSwitch = false;
                SetRegion(0, narrow.Width);
                SetWindowPos(_hwnd, 0, end.X, end.Y, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
                settleFrames = 5;
                return;
            }
            if (settleFrames >= 0)
            {
                if (settleFrames-- > 0)
                {
                    if (settleFrames == 2)
                    {
                        // Page shifted left behind the region at the narrow spot: drop the panel from the layout
                        collapse?.Invoke();
                        shift.X = 0;
                    }
                    else if (settleFrames == 0)
                    {
                        _appWindow.MoveAndResize(end); // the visible pixels already match the narrow window
                    }
                    return;
                }
                StopWindowBoundsAnimation();
                SetWindowRgn(_hwnd, nint.Zero, true);
                return;
            }

            if (!switched)
            {
                // XAML moves the page right inside the window now; the window follows next frame, when
                // that page is on screen (XAML presents a frame after a Win32 move takes effect)
                switched = true;
                shift.X = 0;
                return;
            }
            sw ??= Stopwatch.StartNew();
            double t = Math.Clamp(sw.Elapsed.TotalMilliseconds / durationMs, 0.0, 1.0);
            double eased = 1.0 - Math.Pow(1.0 - t, 3.0); // cubic ease-out, same as the Settings panel
            double openFactor = opening ? eased : 1.0 - eased;
            int content = (int)Math.Round(Lerp(contentFrom, contentTo, eased));
            int revealed = (int)Math.Round(panelPx * openFactor);
            SetRegion(panelPx - revealed, panelPx + narrow.Width);
            SetWindowPos(_hwnd, 0, content - panelPx, wide.Y, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
            if (t < 1.0)
            {
                return;
            }
            if (opening)
            {
                StopWindowBoundsAnimation();
                _appWindow.MoveAndResize(end);
                SetWindowRgn(_hwnd, nint.Zero, true);
                return;
            }
            // Closing: page back to the window's left edge now, the window follows next frame (see opening)
            shift.X = -panelDips;
            closingSwitch = true;
        };
        CompositionTarget.Rendering += _windowBoundsAnimationHandler;
        return true;
    }

    private void ApplyPeekPanelLayout()
    {
        UpdateBandCorners();
        if (_isLauncherVisible)
        {
            ApplyPresentationLayout(ViewModel.CurrentPresentationMode); // the window grows / shrinks by the panel
        }
    }

    /// <summary>Same timing and ease as the Settings panel (220 ms in, 170 ms out, cubic ease-out): it slides out from behind the results, toward the left edge.</summary>
    private void AnimatePeekPanel(bool opening, Action? done)
    {
        if (PeekSidePanel.RenderTransform is not TranslateTransform slide)
        {
            slide = new TranslateTransform();
            PeekSidePanel.RenderTransform = slide;
        }
        if (!Motion.Enabled)
        {
            slide.X = 0;
            PeekSidePanel.Opacity = 1;
            done?.Invoke();
            return;
        }
        var duration = new Duration(TimeSpan.FromMilliseconds(opening ? 220 : 170));
        var ease = new Microsoft.UI.Xaml.Media.Animation.CubicEase { EasingMode = opening ? Microsoft.UI.Xaml.Media.Animation.EasingMode.EaseOut : Microsoft.UI.Xaml.Media.Animation.EasingMode.EaseIn };
        var move = new Microsoft.UI.Xaml.Media.Animation.DoubleAnimation
        {
            From = opening ? 48 : 0, To = opening ? 0 : 48, Duration = duration, EasingFunction = ease
        };
        var fade = new Microsoft.UI.Xaml.Media.Animation.DoubleAnimation
        {
            From = opening ? 0 : 1, To = opening ? 1 : 0, Duration = duration, EasingFunction = ease
        };
        Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTarget(move, slide);
        Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTargetProperty(move, "X");
        Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTarget(fade, PeekSidePanel);
        Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTargetProperty(fade, "Opacity");
        var storyboard = new Microsoft.UI.Xaml.Media.Animation.Storyboard();
        storyboard.Children.Add(move);
        storyboard.Children.Add(fade);
        storyboard.Completed += (_, _) =>
        {
            if (ReferenceEquals(_peekPanelStoryboard, storyboard))
            {
                _peekPanelStoryboard = null;
            }
            done?.Invoke();
            if (!opening)
            {
                slide.X = 0;
                PeekSidePanel.Opacity = 1;
            }
        };
        _peekPanelStoryboard = storyboard;
        storyboard.Begin();
    }

    /// <summary>Header and footer bands round only the corners that are the window's outer edge.</summary>
    private void UpdateBandCorners()
    {
        double left = _isPeekPinned ? 0 : 8, right = _isCompanionOpen ? 0 : 8;
        HeaderDragBand.CornerRadius = new CornerRadius(left, right, 0, 0);
        FooterBand.CornerRadius = new CornerRadius(0, 0, right, left);
    }

    private void HookPeekFollow()
    {
        if (_peekFollowHooked)
        {
            return;
        }
        _peekFollowHooked = true;
        ViewModel.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(SearchViewModel.SelectedResult) && _isPeekPinned && ViewModel.SelectedResult is { } selected)
            {
                DispatcherQueue.TryEnqueue(() => SchedulePeekFollow(selected));
            }
        };
    }

    /// <summary>Arrowing through results: only the row you stop on loads (debounced).</summary>
    private void SchedulePeekFollow(SearchResult? target)
    {
        _peekFollowTarget = target;
        if (_peekFollowTimer is null)
        {
            _peekFollowTimer = DispatcherQueue.CreateTimer();
            _peekFollowTimer.Interval = TimeSpan.FromMilliseconds(180);
            _peekFollowTimer.IsRepeating = false;
            _peekFollowTimer.Tick += (_, _) =>
            {
                if (_isPeekPinned)
                {
                    ShowPeekInPanel(_peekFollowTarget, allowNetwork: false);
                }
            };
        }
        _peekFollowTimer.Stop();
        _peekFollowTimer.Start();
    }

    private void ShowPeekInPanel(SearchResult? result, bool allowNetwork)
    {
        if (result is not null && ReferenceEquals(result, _peekShown) && _peekResult is not null)
        {
            return; // already showing (selection echoes back from the list)
        }
        _peekCts?.Cancel();
        _peekShown = result;
        _peekResult = null;
        _panelModel?.Hide();
        ClearSurface(PanelSurface);
        PeekPanelProgress.IsActive = false;
        PeekPanelMessage.Text = string.Empty;
        var hasItem = result is not null;
        PeekPanelTitle.Text = result?.Name ?? string.Empty;
        PeekPanelActions.Visibility = hasItem ? Visibility.Visible : Visibility.Collapsed;
        PeekPanelToolbar.Opacity = hasItem ? 1 : 0.4;
        PeekPanelToolbar.IsHitTestVisible = hasItem;
        UpdatePeekFavoriteButton();
        PeekPanelDetailsSection.Visibility = hasItem ? Visibility.Visible : Visibility.Collapsed;
        if (result is null)
        {
            PeekPanelView.Visibility = Visibility.Collapsed;
            PeekPanelMessage.Text = Loc.T("Select a file to see its preview and details here");
            ClearPeekDetails();
            return;
        }

        PeekPanelFullButton.IsEnabled = !result.IsDirectory;
        ShowPeekDetails(BaseFacts(result));
        if (string.Equals(result.Extension, ".lnk", StringComparison.OrdinalIgnoreCase))
        {
            ShowShortcutInPanel(result, allowNetwork);
        }
        else if (result.CanPeek)
        {
            LoadPeek(result, PanelSurface, allowNetwork, AddPeekFacts);
        }
        else if (PanelModelViewer.CanShow(result.Extension, result.Size))
        {
            ShowStepInPanel(result, allowNetwork);
        }
        else
        {
            ShowPeekIcon(result); // bigger STEP/IGES: the thumbnail or icon only
        }
    }

    private PanelModelViewer? _panelModel;

    /// <summary>STEP/IGES up to 20 MB, through the viewer's CAD kernel; the icon while it loads or when it can't.</summary>
    private async void ShowStepInPanel(SearchResult result, bool allowNetwork)
    {
        bool isNetwork = result.FullPath.StartsWith(@"\\", StringComparison.Ordinal);
        if (isNetwork && !allowNetwork && string.Equals(_settingsService.Current.ThumbnailMode, "CacheOnlyUnc", StringComparison.OrdinalIgnoreCase))
        {
            ShowPeekIcon(result);
            PeekPanelMessage.Text = Loc.T("Network file: press Space or the eye button to load it");
            return;
        }
        var shown = _peekShown;
        var cts = new CancellationTokenSource();
        _peekCts = cts;
        PeekPanelView.Visibility = Visibility.Collapsed;
        PeekPanelProgress.IsActive = true;
        _panelModel ??= new PanelModelViewer(PeekPanelCard, () => PeekPanelCard.ActualTheme == ElementTheme.Light ? "light" : "dark");
        string? error;
        try
        {
            error = await _panelModel.ShowAsync(result.FullPath, result.Name, result.Size, cts.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (TimeoutException)
        {
            error = "timeout";
        }
        if (!ReferenceEquals(shown, _peekShown) || cts.IsCancellationRequested)
        {
            return;
        }
        PeekPanelProgress.IsActive = false;
        if (error is not null)
        {
            App.Log.Write(Microsoft.Extensions.Logging.LogLevel.Information, "Peek", $"Panel STEP view failed for {result.FullPath}: {error}");
            _panelModel.Hide();
            ShowPeekIcon(result);
        }
    }

    /// <summary>Recent files are shortcuts: show what they point to, and peek it when it's a photo, PDF or model.</summary>
    private async void ShowShortcutInPanel(SearchResult shortcut, bool allowNetwork)
    {
        ShowPeekIcon(shortcut);
        var lnkPath = shortcut.FullPath;
        var target = await Task.Run(() =>
        {
            var path = ShortcutResolver.TryGetTarget(lnkPath);
            if (path is null)
            {
                return null;
            }
            var isNetwork = path.StartsWith(@"\\", StringComparison.Ordinal);
            var result = new SearchResult
            {
                Name = Path.GetFileName(path.TrimEnd('\\')) is { Length: > 0 } n ? n : path,
                FullPath = path,
                ParentPath = Path.GetDirectoryName(path) ?? string.Empty,
                Extension = Path.GetExtension(path)
            };
            if (isNetwork)
            {
                return result; // never touch a share just to describe a shortcut
            }
            try
            {
                var info = new FileInfo(path);
                if (info.Exists)
                {
                    return new SearchResult
                    {
                        Name = result.Name, FullPath = path, ParentPath = result.ParentPath, Extension = result.Extension,
                        Size = info.Length, ModifiedUtc = info.LastWriteTimeUtc
                    };
                }
                if (Directory.Exists(path))
                {
                    return new SearchResult
                    {
                        Name = result.Name, FullPath = path, ParentPath = result.ParentPath, IsDirectory = true,
                        ModifiedUtc = Directory.GetLastWriteTimeUtc(path)
                    };
                }
            }
            catch (Exception)
            {
            }
            return result;
        });
        if (!ReferenceEquals(_peekShown, shortcut))
        {
            return; // the selection moved on
        }
        if (target is null)
        {
            return;
        }
        var facts = new List<(string, string)>
        {
            (Loc.T("Type"), Loc.T("Shortcut to") + " " + ShellThumbnailService.GetTypeName(target.FullPath, target.Extension, target.IsDirectory)),
            (Loc.T("Points to"), target.FullPath)
        };
        if (target.Size is { } size)
        {
            facts.Add((Loc.T("Size"), SearchResult.FormatSize(size)));
        }
        if (target.ModifiedUtc is { } modified)
        {
            facts.Add((Loc.T("Modified"), FormatDate(modified)));
        }
        facts.Add((Loc.T("Shortcut in"), shortcut.ParentPath));
        ShowPeekDetails(facts);
        if (target.CanPeek)
        {
            LoadPeek(target, PanelSurface, allowNetwork, AddPeekFacts);
        }
        else
        {
            ShowPeekIcon(target);
        }
    }

    /// <summary>Like Explorer's details pane: a large icon when there is nothing to draw.</summary>
    private async void ShowPeekIcon(SearchResult result)
    {
        ClearSurface(PanelSurface);
        PeekPanelView.Visibility = Visibility.Collapsed;
        var shown = _peekShown;
        // The picture saved in a DWG or SolidWorks file fills the panel (the list and gallery keep the CAD icon)
        var drawing = await ShellThumbnailService.TryLoadSavedPictureAsync(result.FullPath, result.Extension, result.IsDirectory, 640, default);
        if (drawing is not null)
        {
            if (ReferenceEquals(shown, _peekShown) && _peekResult is null)
            {
                PeekPanelImage.Source = drawing;
                PeekPanelImage.Visibility = Visibility.Visible;
            }
            return;
        }
        var icon = ShellThumbnailService.TryGetCachedIcon(result.FullPath, result.Extension, result.IsDirectory, 96)
            ?? await ShellThumbnailService.ResolveIconAsync(result.FullPath, result.Extension, result.IsDirectory, 96);
        if (!ReferenceEquals(shown, _peekShown) || _peekResult is not null)
        {
            return;
        }
        if (icon is not null)
        {
            PeekPanelIcon.Source = icon;
            PeekPanelIcon.Visibility = Visibility.Visible;
        }
        else
        {
            PeekPanelGlyph.Glyph = result.IconGlyph;
            PeekPanelGlyph.Foreground = new SolidColorBrush(ParseHexColor(result.IconColorHex));
            PeekPanelGlyph.Visibility = Visibility.Visible;
        }
    }

    private static Windows.UI.Color ParseHexColor(string hex)
    {
        hex = hex.TrimStart('#');
        byte a = 255;
        if (hex.Length == 8)
        {
            a = Convert.ToByte(hex[..2], 16);
            hex = hex[2..];
        }
        return Windows.UI.Color.FromArgb(a, Convert.ToByte(hex[..2], 16), Convert.ToByte(hex[2..4], 16), Convert.ToByte(hex[4..6], 16));
    }

    private static string FormatDate(DateTime utc) =>
        utc.ToLocalTime().ToString("g", System.Globalization.CultureInfo.CurrentCulture);

    /// <summary>From the index only: nothing here opens the file.</summary>
    private static List<(string, string)> BaseFacts(SearchResult result)
    {
        var facts = new List<(string, string)>
        {
            (Loc.T("Type"), ShellThumbnailService.GetTypeName(result.FullPath, result.Extension, result.IsDirectory))
        };
        if (!result.IsDirectory && result.Size is { } size)
        {
            facts.Add((Loc.T("Size"), SearchResult.FormatSize(size)));
        }
        if (result.ModifiedUtc is { } modified)
        {
            facts.Add((Loc.T("Modified"), FormatDate(modified)));
        }
        if (!string.IsNullOrEmpty(result.ParentPath))
        {
            facts.Add((Loc.T("Location"), result.ParentPath));
        }
        if (!string.IsNullOrEmpty(result.RootName))
        {
            facts.Add((Loc.T("Indexed in"), result.RootName));
        }
        return facts;
    }

    private void ClearPeekDetails()
    {
        PeekPanelDetails.Children.Clear();
        PeekPanelDetails.RowDefinitions.Clear();
    }

    private void ShowPeekDetails(IEnumerable<(string Label, string Value)> facts)
    {
        ClearPeekDetails();
        AddPeekFacts(facts);
    }

    private void AddPeekFacts(IEnumerable<(string Label, string Value)> facts)
    {
        foreach (var (label, value) in facts)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                continue;
            }
            var row = PeekPanelDetails.RowDefinitions.Count;
            PeekPanelDetails.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var name = new TextBlock
            {
                Text = label,
                FontSize = 12,
                Foreground = ThemeBrushes.TextSecondary(PeekPanelDetails)
            };
            var text = new TextBlock
            {
                Text = value,
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                MaxLines = 4,
                TextTrimming = TextTrimming.CharacterEllipsis,
                IsTextSelectionEnabled = true
            };
            ToolTipService.SetToolTip(text, value);
            Grid.SetRow(name, row);
            Grid.SetRow(text, row);
            Grid.SetColumn(text, 1);
            PeekPanelDetails.Children.Add(name);
            PeekPanelDetails.Children.Add(text);
        }
    }

    private void AddPeekFacts(PeekContent content) => AddPeekFacts(content.Facts);

    private void PeekPanelOpen_Click(object sender, RoutedEventArgs e)
    {
        if (_peekShown is { } item)
        {
            ViewModel.OpenResultItem(item);
        }
    }

    private void PeekPanelFavorite_Click(object sender, RoutedEventArgs e)
    {
        if (_peekShown is { } item)
        {
            ToggleFavorite(item);
            UpdatePeekFavoriteButton();
        }
    }

    private void UpdatePeekFavoriteButton()
    {
        var isFavorite = _peekShown is { } item && ViewModel.IsFavorite(item);
        PeekPanelFavoriteIcon.Glyph = isFavorite ? "\uE735" : "\uE734"; // filled / outline star, as on the result rows
        var tip = Loc.T(isFavorite ? "Remove from favourites (Ctrl+D)" : "Add to favourites (Ctrl+D)");
        ToolTipService.SetToolTip(PeekPanelFavoriteButton, tip);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(PeekPanelFavoriteButton, tip);
    }

    private async void PeekPanelCopy_Click(object sender, RoutedEventArgs e)
    {
        if (_peekShown is { } item)
        {
            await CopyItemOrPathToClipboardAsync(item);
        }
    }

    private void PeekPanelCopyPath_Click(object sender, RoutedEventArgs e)
    {
        if (_peekShown is { } item)
        {
            CopyPathToClipboard(item);
        }
    }

    private void PeekPanelProperties_Click(object sender, RoutedEventArgs e)
    {
        if (_peekShown is { } item)
        {
            ViewModel.ShowResultItemProperties(item);
        }
    }

    /// <summary>Panel toggles keep the Windows icon with the bar on the panel's side; an open panel shows as a pressed tile.</summary>
    private static void SetToggleLook(Button button, bool open)
    {
        button.Background = open
            ? ThemeBrushes.SubtleSecondary(button)
            : new SolidColorBrush(Microsoft.UI.Colors.Transparent);
    }

    private void PeekPanelFolder_Click(object sender, RoutedEventArgs e)
    {
        if (_peekShown is { } item)
        {
            ViewModel.RevealResultItemInExplorer(item);
        }
    }

    /// <summary>
    /// Recent and Favourites open on a single click. With the panel open, the first click shows the
    /// file here instead; clicking it again (or double-click, or Enter) opens it.
    /// </summary>
    private bool TryPeekInsteadOfOpen(ListViewBase list, SearchResult item)
    {
        if (!_isPeekPinned || ReferenceEquals(list.SelectedItem, item) && ReferenceEquals(_peekShown, item))
        {
            return false;
        }
        list.SelectedItem = item;
        _peekFollowTimer?.Stop();
        ShowPeekInPanel(item, allowNetwork: true);
        return true;
    }

    private void PeekFollowList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isPeekPinned && sender is ListViewBase { SelectedItem: SearchResult item } && !ReferenceEquals(item, _peekShown))
        {
            SchedulePeekFollow(item);
        }
    }

    private static string DescribeForPeek(SearchResult result) =>
        string.IsNullOrEmpty(result.ParentPath) ? result.FormattedMetadata : result.FormattedMetadata + "\n" + result.ParentPath;

    private static void ClearSurface(PeekSurface surface)
    {
        surface.View.Clear();
        surface.Picture.Source = null;
        surface.Picture.Visibility = Visibility.Collapsed;
        surface.View.Visibility = Visibility.Visible;
        if (surface.Icon is { } icon)
        {
            icon.Source = null;
            icon.Visibility = Visibility.Collapsed;
        }
        if (surface.Glyph is { } glyph)
        {
            glyph.Visibility = Visibility.Collapsed;
        }
    }

    private static void ShowOnSurface(PeekSurface surface, object content)
    {
        if (content is MeshData mesh)
        {
            surface.Picture.Source = null;
            surface.Picture.Visibility = Visibility.Collapsed;
            surface.View.Visibility = Visibility.Visible;
            surface.View.Show(mesh);
        }
        else if (content is ImageSource image)
        {
            surface.View.Clear();
            surface.View.Visibility = Visibility.Collapsed;
            surface.Picture.Source = image;
            surface.Picture.Visibility = Visibility.Visible;
        }
    }

    private async void LoadPeek(SearchResult result, PeekSurface surface, bool allowNetwork, Action<PeekContent>? loaded = null)
    {
        _peekCts?.Cancel();
        var cts = new CancellationTokenSource();
        _peekCts = cts;
        _peekResult = result;
        var kind = result.PeekKind;
        surface.Message.Text = string.Empty;
        if (surface.Hint is { } hint)
        {
            hint.Visibility = kind == PeekKind.Model ? Visibility.Visible : Visibility.Collapsed;
        }

        string key = result.FullPath + "|" + result.ModifiedUtc?.Ticks + "|" + result.Size;
        if (_peekCache.TryGetValue(key, out var cached))
        {
            surface.Progress.IsActive = false;
            ShowOnSurface(surface, cached.Visual);
            loaded?.Invoke(cached);
            return;
        }

        // Following the selection never opens network files on its own when thumbnails are
        // cache-only for shares: the user asks for it with Space or the eye button.
        bool isNetwork = result.FullPath.StartsWith(@"\\", StringComparison.Ordinal);
        if (isNetwork && !allowNetwork && string.Equals(_settingsService.Current.ThumbnailMode, "CacheOnlyUnc", StringComparison.OrdinalIgnoreCase))
        {
            ClearSurface(surface);
            surface.Progress.IsActive = false;
            surface.Message.Text = Loc.T("Network file: press Space or the eye button to load it");
            return;
        }

        ClearSurface(surface);
        surface.Progress.IsActive = true;
        try
        {
            PeekContent content = kind switch
            {
                PeekKind.Model => MeshContent(await ReadMeshAsync(result, cts.Token)),
                PeekKind.Image => await DecodePhotoAsync(result.FullPath, cts.Token),
                PeekKind.Pdf => await RenderPdfFirstPageAsync(result.FullPath, cts.Token),
                PeekKind.Svg => new PeekContent(await DecodeSvgAsync(result.FullPath, cts.Token), []),
                PeekKind.Dxf => new PeekContent(await DrawDxfAsync(result.FullPath, cts.Token), []),
                PeekKind.Video => await VideoFrameAsync(result.FullPath, cts.Token),
                _ => throw new MeshNotSupportedException("Not a type the quick peek shows")
            };
            if (cts.IsCancellationRequested)
            {
                return;
            }
            Remember(key, content);
            ShowOnSurface(surface, content.Visual);
            loaded?.Invoke(content);
        }
        catch (OperationCanceledException)
        {
            if (!cts.IsCancellationRequested)
            {
                // timed out (not replaced by another selection)
                surface.Message.Text = Loc.T("The file could not be read.") + "\n" + Loc.T("Full preview can still open it.");
            }
        }
        catch (MeshNotSupportedException ex)
        {
            if (!cts.IsCancellationRequested)
            {
                surface.Message.Text = Loc.T(ex.Message) + "\n" + Loc.T("Full preview can still open it.");
            }
        }
        catch (Exception ex)
        {
            App.Log.Write(Microsoft.Extensions.Logging.LogLevel.Warning, "Peek", $"Quick peek ({kind}) failed for {result.FullPath}", ex);
            if (!cts.IsCancellationRequested)
            {
                surface.Message.Text = Loc.T("The file could not be read.") + "\n" + Loc.T("Full preview can still open it.");
            }
        }
        finally
        {
            if (ReferenceEquals(_peekCts, cts))
            {
                surface.Progress.IsActive = false;
            }
        }
    }

    private static Task<MeshData> ReadMeshAsync(SearchResult result, CancellationToken ct)
    {
        var path = result.FullPath;
        var ext = result.Extension;
        return Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16);
            if (stream.Length > MeshReader.MaxPeekBytes)
            {
                throw new MeshNotSupportedException("The file is too big for the quick peek");
            }
            return MeshReader.Read(stream, ext, path);
        }, ct);
    }

    /// <summary>Bytes are read on a background thread; decoding is scaled down so a 40 MP photo stays small.</summary>
    private static async Task<byte[]> ReadAllBytesAsync(string path, long maxBytes, CancellationToken ct) =>
        await Task.Run(() =>
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16);
            if (stream.Length > maxBytes)
            {
                throw new MeshNotSupportedException("The file is too big for the quick peek");
            }
            var bytes = new byte[stream.Length];
            stream.ReadExactly(bytes);
            return bytes;
        }, ct);

    private static async Task<ImageSource> DecodeImageAsync(string path, long maxBytes, CancellationToken ct, int decodeWidth = 720)
    {
        var bytes = await ReadAllBytesAsync(path, maxBytes, ct);
        ct.ThrowIfCancellationRequested();
        using var stream = new Windows.Storage.Streams.InMemoryRandomAccessStream();
        await stream.WriteAsync(System.Runtime.InteropServices.WindowsRuntime.WindowsRuntimeBufferExtensions.AsBuffer(bytes));
        stream.Seek(0);
        var bitmap = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage { DecodePixelWidth = decodeWidth, DecodePixelType = Microsoft.UI.Xaml.Media.Imaging.DecodePixelType.Logical };
        await bitmap.SetSourceAsync(stream);
        return bitmap;
    }

    /// <summary>First page of a PDF via Windows.Data.Pdf (built into Windows, no extra package).</summary>
    private static async Task<PeekContent> RenderPdfFirstPageAsync(string path, CancellationToken ct, uint width = 900, long maxBytes = PeekSupport.MaxPdfBytes)
    {
        var bytes = await ReadAllBytesAsync(path, maxBytes, ct);
        ct.ThrowIfCancellationRequested();
        using var source = new Windows.Storage.Streams.InMemoryRandomAccessStream();
        await source.WriteAsync(System.Runtime.InteropServices.WindowsRuntime.WindowsRuntimeBufferExtensions.AsBuffer(bytes));
        source.Seek(0);
        Windows.Data.Pdf.PdfDocument document;
        try
        {
            document = await Windows.Data.Pdf.PdfDocument.LoadFromStreamAsync(source);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            throw new MeshNotSupportedException("This PDF is protected or damaged");
        }
        if (document.PageCount == 0)
        {
            throw new MeshNotSupportedException("This PDF has no pages");
        }
        using var page = document.GetPage(0);
        using var rendered = new Windows.Storage.Streams.InMemoryRandomAccessStream();
        await page.RenderToStreamAsync(rendered, new Windows.Data.Pdf.PdfPageRenderOptions
        {
            DestinationWidth = width,
            BackgroundColor = Microsoft.UI.Colors.White
        });
        rendered.Seek(0);
        var bitmap = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage();
        await bitmap.SetSourceAsync(rendered);
        return new PeekContent(bitmap, [(Loc.T("Pages"), document.PageCount.ToString(System.Globalization.CultureInfo.CurrentCulture))]);
    }

    /// <summary>SVG drawn by XAML's own renderer (no scripts, no external files).</summary>
    private static async Task<ImageSource> DecodeSvgAsync(string path, CancellationToken ct, double width = 720)
    {
        var bytes = await ReadAllBytesAsync(path, PeekSupport.MaxSvgBytes, ct);
        return await SvgFromBytesAsync(bytes, ct, width);
    }

    /// <summary>A DXF's lines, arcs and blocks turned into an SVG on a background thread.</summary>
    private static async Task<ImageSource> DrawDxfAsync(string path, CancellationToken ct, double width = 720)
    {
        var svg = await Task.Run(() =>
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16);
            if (file.Length > DxfSvgConverter.MaxPeekBytes)
            {
                throw new MeshNotSupportedException("The file is too big for the quick peek");
            }
            return System.Text.Encoding.UTF8.GetBytes(DxfSvgConverter.Convert(file));
        }, ct);
        return await SvgFromBytesAsync(svg, ct, width);
    }

    private static async Task<ImageSource> SvgFromBytesAsync(byte[] bytes, CancellationToken ct, double width)
    {
        ct.ThrowIfCancellationRequested();
        using var stream = new Windows.Storage.Streams.InMemoryRandomAccessStream();
        await stream.WriteAsync(System.Runtime.InteropServices.WindowsRuntime.WindowsRuntimeBufferExtensions.AsBuffer(bytes));
        stream.Seek(0);
        var svg = new Microsoft.UI.Xaml.Media.Imaging.SvgImageSource { RasterizePixelWidth = width };
        var status = await svg.SetSourceAsync(stream);
        if (status != Microsoft.UI.Xaml.Media.Imaging.SvgImageSourceLoadStatus.Success)
        {
            throw new MeshNotSupportedException("This SVG can't be drawn here");
        }
        return svg;
    }

    /// <summary>A still frame Windows makes for the video (reads only what it needs), plus length and size.</summary>
    private static async Task<PeekContent> VideoFrameAsync(string path, CancellationToken outer, uint size = 720)
    {
        // An odd codec or a slow share can stall the frame: never hold the panel or a gallery slot for long
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(outer);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        var ct = timeout.Token;
        var file = await Windows.Storage.StorageFile.GetFileFromPathAsync(path).AsTask(ct);
        using var thumb = await file.GetThumbnailAsync(Windows.Storage.FileProperties.ThumbnailMode.SingleItem, size,
            Windows.Storage.FileProperties.ThumbnailOptions.ResizeThumbnail).AsTask(ct);
        if (thumb is null || thumb.Type != Windows.Storage.FileProperties.ThumbnailType.Image)
        {
            throw new MeshNotSupportedException("Windows has no picture for this video");
        }
        var bitmap = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage();
        await bitmap.SetSourceAsync(thumb).AsTask(ct);
        var facts = new List<(string, string)>();
        try
        {
            var props = await file.Properties.GetVideoPropertiesAsync().AsTask(ct);
            if (props.Duration > TimeSpan.Zero)
            {
                facts.Add((Loc.T("Length"), props.Duration.ToString(props.Duration.TotalHours >= 1 ? @"h\:mm\:ss" : @"m\:ss", System.Globalization.CultureInfo.InvariantCulture)));
            }
            if (props.Width > 0 && props.Height > 0)
            {
                facts.Add((Loc.T("Dimensions"), $"{props.Width} × {props.Height}"));
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // the frame is enough
        }
        return new PeekContent(bitmap, facts);
    }

    private static PeekContent MeshContent(MeshData mesh) =>
        new(mesh, [(Loc.T("Triangles"), mesh.TriangleCount.ToString("N0", System.Globalization.CultureInfo.CurrentCulture))]);

    /// <summary>The photo plus its real size in pixels (read from the header, not the scaled-down decode).</summary>
    private static async Task<PeekContent> DecodePhotoAsync(string path, CancellationToken ct)
    {
        var bytes = await ReadAllBytesAsync(path, PeekSupport.MaxImageBytes, ct);
        ct.ThrowIfCancellationRequested();
        using var stream = new Windows.Storage.Streams.InMemoryRandomAccessStream();
        await stream.WriteAsync(System.Runtime.InteropServices.WindowsRuntime.WindowsRuntimeBufferExtensions.AsBuffer(bytes));
        var facts = new List<(string, string)>();
        try
        {
            stream.Seek(0);
            var decoder = await Windows.Graphics.Imaging.BitmapDecoder.CreateAsync(stream);
            facts.Add((Loc.T("Dimensions"), $"{decoder.OrientedPixelWidth} × {decoder.OrientedPixelHeight}"));
        }
        catch (Exception)
        {
            // no codec for the header: the picture itself may still decode
        }
        stream.Seek(0);
        var bitmap = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage { DecodePixelWidth = 720, DecodePixelType = Microsoft.UI.Xaml.Media.Imaging.DecodePixelType.Logical };
        await bitmap.SetSourceAsync(stream);
        return new PeekContent(bitmap, facts);
    }

    private void Remember(string key, PeekContent content)
    {
        if (_peekCache.ContainsKey(key))
        {
            return;
        }
        _peekCache[key] = content;
        _peekCacheOrder.Enqueue(key);
        while (_peekCacheOrder.Count > 6)
        {
            _peekCache.Remove(_peekCacheOrder.Dequeue());
        }
    }

    private static T? FindDescendant<T>(DependencyObject root, string name) where T : FrameworkElement
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T element && element.Name == name)
            {
                return element;
            }
            if (FindDescendant<T>(child, name) is { } found)
            {
                return found;
            }
        }
        return null;
    }
}
