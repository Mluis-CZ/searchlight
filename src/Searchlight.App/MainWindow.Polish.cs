using Searchlight.Core.Localization;
using Searchlight.Core.Models;
using Searchlight.Core.Search;
using Searchlight.Core.ViewModels;
using Searchlight.App.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.System;

namespace Searchlight.App;

/// <summary>
/// Row polish and the small helpers around the search box: typed letters highlighted in names,
/// hover actions, favourites, filter chips, past searches and the key-hint line in the footer.
/// </summary>
public sealed partial class MainWindow
{
    private bool _polishHooked;

    /// <summary>Called once from the constructor path (first UpdateEmptyStateVisibility).</summary>
    private void HookPolish()
    {
        if (_polishHooked)
        {
            return;
        }
        _polishHooked = true;
        ViewModel.PropertyChanged += (_, args) =>
        {
            switch (args.PropertyName)
            {
                case nameof(SearchViewModel.SelectedResult):
                case nameof(SearchViewModel.HasFreshnessWarning):
                    DispatcherQueue.TryEnqueue(UpdateKeyHints);
                    break;
                case nameof(SearchViewModel.HasFilterChips):
                case nameof(SearchViewModel.HasPastSearchSuggestions):
                    DispatcherQueue.TryEnqueue(UpdateQueryChipsBar);
                    break;
            }
        };
        UpdateQueryChipsBar();
        UpdateKeyHints();
        InitializeGalleryView();
    }

    // ---- Name highlight + favourite star on each row ----

    private void DecorateRow(Grid rootGrid, SearchResult result)
    {
        if (rootGrid.FindName("ResultNameText") is TextBlock name)
        {
            ApplyNameHighlight(name, result.Name, ViewModel.Query);
        }
        if (rootGrid.FindName("FavoriteMarker") is UIElement marker)
        {
            marker.Visibility = ViewModel.IsFavorite(result) ? Visibility.Visible : Visibility.Collapsed;
        }
        if (rootGrid.FindName("TileFavoriteBadge") is UIElement badge)
        {
            badge.Visibility = ViewModel.IsFavorite(result) ? Visibility.Visible : Visibility.Collapsed;
        }
        UpdateStarButton(rootGrid, result);
    }

    private static void ApplyNameHighlight(TextBlock block, string name, string? query)
    {
        block.Inlines.Clear();
        var ranges = NameHighlighter.Ranges(name, query);
        if (ranges.Count == 0)
        {
            block.Text = name;
            return;
        }
        var accent = (Brush)Application.Current.Resources["AccentTextFillColorPrimaryBrush"];
        var at = 0;
        foreach (var (start, length) in ranges)
        {
            if (start > at)
            {
                block.Inlines.Add(new Run { Text = name[at..start] });
            }
            block.Inlines.Add(new Run { Text = name.Substring(start, length), Foreground = accent, FontWeight = Microsoft.UI.Text.FontWeights.Bold });
            at = start + length;
        }
        if (at < name.Length)
        {
            block.Inlines.Add(new Run { Text = name[at..] });
        }
    }

    /// <summary>The query changed but the rows stayed (same results): redo the highlight on visible rows.</summary>
    private void RefreshVisibleRows()
    {
        foreach (var list in new ListViewBase[] { ResultsListView, RecentFilesListView, FavoritesListView, GalleryGridView })
        {
            for (var i = 0; i < list.Items.Count; i++)
            {
                if (list.ContainerFromIndex(i) is SelectorItem { ContentTemplateRoot: Grid root } && list.Items[i] is SearchResult r)
                {
                    DecorateRow(root, r);
                }
            }
        }
    }

    // ---- Hover actions ----

    private void ResultRow_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (sender is Grid row && row.FindName("RowHoverActions") is UIElement actions)
        {
            actions.IsHitTestVisible = true;
            FadeTo(actions, 1);
        }
    }

    private void ResultRow_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (sender is Grid row && row.FindName("RowHoverActions") is UIElement actions)
        {
            actions.IsHitTestVisible = false; // invisible buttons never catch a click meant for the row
            FadeTo(actions, 0);
        }
    }

    private static void FadeTo(UIElement element, double to)
    {
        if (!Services.Motion.Enabled)
        {
            element.Opacity = to;
            return;
        }
        var animation = new DoubleAnimation { To = to, Duration = TimeSpan.FromMilliseconds(120), EnableDependentAnimation = false };
        Storyboard.SetTarget(animation, element);
        Storyboard.SetTargetProperty(animation, "Opacity");
        var board = new Storyboard();
        board.Children.Add(animation);
        board.Begin();
    }

    private void RowActionFolder_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: SearchResult result })
        {
            ViewModel.RevealResultItemInExplorer(result);
        }
    }

    private void RowActionCopyPath_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: SearchResult result })
        {
            CopyPathToClipboard(result);
            ViewModel.StatusText = Loc.F("Copied path of {0}", result.Name);
        }
    }

    private void RowActionStar_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: SearchResult result })
        {
            ToggleFavorite(result);
        }
    }

    // ---- Favourites ----

    private void ToggleFavorite(SearchResult result)
    {
        ViewModel.ToggleFavorite(result);
        ViewModel.StatusText = ViewModel.IsFavorite(result)
            ? Loc.F("Added {0} to favourites", result.Name)
            : Loc.F("Removed {0} from favourites", result.Name);
        RefreshVisibleRows();
        UpdateFavoritesPanel();
    }

    private void UpdateStarButton(Grid rootGrid, SearchResult result)
    {
        if (rootGrid.FindName("RowStarButton") is not Button star)
        {
            return;
        }
        var isFavorite = ViewModel.IsFavorite(result);
        if (star.Content is FontIcon icon)
        {
            icon.Glyph = isFavorite ? "" : "";
        }
        var label = Loc.T(isFavorite ? "Remove from favourites" : "Add to favourites");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(star, label);
        ToolTipService.SetToolTip(star, label + " (Ctrl+D)");
    }

    private void UpdateFavoriteMenuItem(MenuFlyout flyout, SearchResult result)
    {
        foreach (var item in flyout.Items)
        {
            if (item is MenuFlyoutItem { Name: "FavoriteMenuItem" } fav)
            {
                var isFavorite = ViewModel.IsFavorite(result);
                fav.Text = Loc.T(isFavorite ? "Remove from favourites" : "Add to favourites");
                if (fav.Icon is FontIcon icon)
                {
                    icon.Glyph = isFavorite ? "" : "";
                }
            }
        }
    }

    private void ContextMenuFavorite_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuFlyoutItem { Tag: SearchResult result })
        {
            ToggleFavorite(result);
        }
    }

    /// <summary>Favourites sit above the history while the box is empty.</summary>
    private void UpdateFavoritesPanel()
    {
        HookPolish();
        var show = ViewModel.HasFavorites && !ViewModel.IsSearching && string.IsNullOrWhiteSpace(ViewModel.Query);
        var visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (FavoritesPanel.Visibility != visibility)
        {
            FavoritesPanel.Visibility = visibility;
            if (show)
            {
                FadeIn(FavoritesPanel);
            }
        }
        // The compact empty state moves up when favourites take the top
        EmptyStatePanel.Margin = new Thickness(0, show ? 20 : 56, 0, 0);
    }

    private void FavoritesListView_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is SearchResult file && !TryPeekInsteadOfOpen((ListViewBase)sender, file))
        {
            ViewModel.OpenResultItem(file);
        }
    }

    private void FavoritesListView_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (FavoritesListView.SelectedItem is not SearchResult selected)
        {
            return;
        }
        var ctrl = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control)
            .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
        if (e.Key == VirtualKey.Delete || (ctrl && e.Key == VirtualKey.D))
        {
            ToggleFavorite(selected);
            e.Handled = true;
        }
        else if (e.Key == VirtualKey.Enter)
        {
            if (ctrl)
            {
                ViewModel.RevealResultItemInExplorer(selected);
            }
            else
            {
                ViewModel.OpenResultItem(selected);
            }
            e.Handled = true;
        }
    }

    // ---- Filter chips and past searches under the search box ----

    private void UpdateQueryChipsBar()
    {
        QueryChipsBar.Visibility = ViewModel.HasFilterChips || ViewModel.HasPastSearchSuggestions
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void FilterChip_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: FilterToken chip })
        {
            ViewModel.RemoveFilterChip(chip);
            FocusSearchBoxAtEnd();
        }
    }

    private void PastSearch_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string query })
        {
            ViewModel.Query = query;
            FocusSearchBoxAtEnd();
        }
    }

    /// <summary>A tip in the empty state: add its keyword to the box (in: waits for a location name).</summary>
    private void TipChip_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string token })
        {
            var current = ViewModel.Query.TrimEnd();
            ViewModel.Query = current.Length == 0 ? token : current + " " + token;
            if (!token.EndsWith(':'))
            {
                ViewModel.Query += " "; // ready for the search words
            }
            FocusSearchBoxAtEnd();
        }
    }

    private bool _syncingFilterPickers;

    /// <summary>Show what the box already filters by: each picker selects its matching choice.</summary>
    private void SearchSyntaxFlyout_Opening(object sender, object e)
    {
        UiTranslator.TranslateFlyout(SearchSyntaxFlyout);
        _syncingFilterPickers = true;
        try
        {
            FilterLocationCombo.Items.Clear();
            FilterLocationCombo.Items.Add(new ComboBoxItem { Content = Loc.T("Any location"), Tag = string.Empty });
            foreach (var scope in ViewModel.ScopeOptions.Where(o => o.RootId is not null))
            {
                FilterLocationCombo.Items.Add(new ComboBoxItem { Content = scope.DisplayName, Tag = scope.DisplayName });
            }
            foreach (var combo in new[] { FilterTypeCombo, FilterLocationCombo, FilterSizeCombo, FilterModifiedCombo })
            {
                var keyword = (string)combo.Tag;
                var value = SearchQuery.FilterValue(ViewModel.Query, keyword) ?? string.Empty;
                var match = combo.Items.OfType<ComboBoxItem>()
                    .FirstOrDefault(i => string.Equals((string)i.Tag, value, StringComparison.OrdinalIgnoreCase));
                combo.SelectedItem = match;
                // Typed by hand and not in the list: show it as the placeholder instead of a wrong choice
                combo.PlaceholderText = match is null ? value : string.Empty;
            }
        }
        finally
        {
            _syncingFilterPickers = false;
        }
    }

    private void FilterPicker_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingFilterPickers || sender is not ComboBox { Tag: string keyword, SelectedItem: ComboBoxItem { Tag: string value } } combo)
        {
            return;
        }
        combo.PlaceholderText = string.Empty;
        ViewModel.Query = SearchQuery.SetFilter(ViewModel.Query, keyword, value);
    }

    /// <summary>An example in the search filters flyout: add its keyword (example text is just a hint).</summary>
    private void SyntaxChip_Click(object sender, RoutedEventArgs e)
    {
        SearchSyntaxFlyout.Hide();
        TipChip_Click(sender, e);
    }

    private void FocusSearchBoxAtEnd()
    {
        SearchInputBox.Focus(FocusState.Programmatic);
        SearchInputBox.SelectionStart = SearchInputBox.Text.Length;
        SearchInputBox.SelectionLength = 0;
    }

    // ---- Key hints in the footer ----

    private void UpdateKeyHints()
    {
        var selected = ViewModel.SelectedResult;
        // An index warning ("Photos offline") matters more than the hints: it keeps the line
        var show = selected is not null && !string.IsNullOrWhiteSpace(ViewModel.Query) && !ViewModel.HasFreshnessWarning;
        KeyHintsPanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        FreshnessPanel.Visibility = show ? Visibility.Collapsed : Visibility.Visible;
        KeyHintPeek.Visibility = selected is { CanPeek: true } ? Visibility.Visible : Visibility.Collapsed;
    }
}
