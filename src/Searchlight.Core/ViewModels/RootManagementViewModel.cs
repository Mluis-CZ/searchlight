using System.Collections.ObjectModel;
using System.Threading;
using Searchlight.Core.Localization;
using Searchlight.Core.Models;
using Searchlight.Core.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Searchlight.Core.ViewModels;

public sealed partial class RootManagementViewModel : ObservableObject
{
    private readonly ISearchRootService _rootService;
    private readonly IIndexingCoordinator? _indexingCoordinator;
    private readonly WindowsStartupService _startupService;
    private readonly Action<Action>? _uiDispatcher;
    private readonly Dictionary<long, long> _lastProgressSequenceByRoot = new();
    private int _rootsLoadVersion;
    private int _progressEventVersion;
    private readonly ISQLiteIndexRepository? _indexRepository;

    public ObservableCollection<SearchRoot> Roots { get; } = [];

    [ObservableProperty]
    private long? _editingRootId;

    [ObservableProperty]
    private string _editorName = string.Empty;

    [ObservableProperty]
    private string _editorPath = string.Empty;

    [ObservableProperty]
    private string _editorExcludedExtensions = string.Empty;

    [ObservableProperty]
    private string _editorExcludedPrefixes = string.Empty;

    [ObservableProperty]
    private bool _isEditorVisible;

    /// <summary>Also index text inside files for the location being added/edited.</summary>
    [ObservableProperty]
    private bool _editorIndexContent;

    // Until the user flips the switch, a new location's default follows its path (local yes, network no)
    private bool _editorIndexContentTouched;
    private bool _settingIndexContentFromPath;

    partial void OnEditorIndexContentChanged(bool value)
    {
        if (!_settingIndexContentFromPath)
        {
            _editorIndexContentTouched = true;
        }
    }

    partial void OnEditorPathChanged(string value)
    {
        if (EditingRootId.HasValue || _editorIndexContentTouched)
        {
            return;
        }
        _settingIndexContentFromPath = true;
        EditorIndexContent = SearchRoot.DefaultIndexContentFor(value);
        _settingIndexContentFromPath = false;
    }

    [ObservableProperty]
    private bool _runAtWindowsStartup;

    [ObservableProperty]
    private bool _isBusyIndexing;

    [ObservableProperty]
    private string _feedbackMessage = Loc.T("Manage search locations · Disabled roots retain their local index");

    [ObservableProperty]
    private string _feedbackText = Loc.T("Manage search locations · Disabled roots retain their local index");

    [ObservableProperty]
    private string _feedbackGlyph = "\uE946";

    [ObservableProperty]
    private string _feedbackGlyphColorHex = "#60CDFF";

    [ObservableProperty]
    private string _feedbackTone = UiTone.Info;

    partial void OnFeedbackMessageChanged(string value)
    {
        FeedbackGlyph = value.StartsWith('⚠') ? "\uE7BA"
            : value.StartsWith('✕') ? "\uEA39"
            : value.StartsWith('✓') ? "\uE73E"
            : value.StartsWith('⟳') ? "\uE895"
            : "\uE946";

        FeedbackTone = UiTone.FromStatusMessage(value);

        FeedbackGlyphColorHex = value.StartsWith('⚠') ? "#FBBF24"
            : value.StartsWith('✕') ? "#F87171"
            : value.StartsWith('✓') ? "#4ADE80"
            : "#60CDFF";

        FeedbackText = value.TrimStart(' ', '⟳', '✓', '⚠', '✕', '•').TrimStart();
    }

    public string EditorTitle => Loc.T(EditingRootId.HasValue ? "Edit Search Location" : "Add Search Location");

    public RootManagementViewModel(
        ISearchRootService rootService,
        IIndexingCoordinator? indexingCoordinator = null,
        WindowsStartupService? startupService = null,
        Action<Action>? uiDispatcher = null,
        ISQLiteIndexRepository? indexRepository = null)
    {
        ArgumentNullException.ThrowIfNull(rootService);
        _rootService = rootService;
        _indexingCoordinator = indexingCoordinator;
        _startupService = startupService ?? new WindowsStartupService();
        _uiDispatcher = uiDispatcher;
        _indexRepository = indexRepository;
        _runAtWindowsStartup = _startupService.IsStartupEnabled();

        if (_indexingCoordinator is not null)
        {
            _indexingCoordinator.IndexingProgressChanged += OnIndexingProgressChanged;
        }
    }

    public void SetRunAtWindowsStartup(bool enabled)
    {
        _startupService.SetStartupEnabled(enabled);
        RunAtWindowsStartup = _startupService.IsStartupEnabled();
        FeedbackMessage = RunAtWindowsStartup
            ? Loc.T("Enabled automatic background launch at Windows startup.")
            : Loc.T("Disabled automatic launch at Windows startup.");
    }

    private void OnIndexingProgressChanged(object? sender, IndexingProgressEventArgs e)
    {
        if (_uiDispatcher is not null)
        {
            _uiDispatcher(() => ApplyIndexingProgressOnUiThread(e));
            return;
        }

        ApplyIndexingProgressOnUiThread(e);
    }

    private void ApplyIndexingProgressOnUiThread(IndexingProgressEventArgs e)
    {
        // Drop out-of-order events — a queued Syncing progress event landing after
        // Ready would otherwise overwrite the badge and freeze the status bar mid-sync
        if (e.Sequence != 0 &&
            _lastProgressSequenceByRoot.TryGetValue(e.RootId, out var lastSeq) &&
            e.Sequence <= lastSeq)
        {
            return;
        }
        _lastProgressSequenceByRoot[e.RootId] = e.Sequence;
        _progressEventVersion++;

        IsBusyIndexing = e.Status is SearchRootStatus.Scanning or SearchRootStatus.Syncing;

        FeedbackMessage = e.Status switch
        {
            SearchRootStatus.Scanning => Loc.F("⟳ Scanning '{0}': {1:N0} items indexed ({2:0.1} s)...", e.RootName, e.ProcessedItems, e.ElapsedMilliseconds / 1000.0),
            SearchRootStatus.Syncing => Loc.F("⟳ Synchronizing '{0}': {1:N0} items checked/updated ({2:0.1} s)...", e.RootName, e.ProcessedItems, e.ElapsedMilliseconds / 1000.0),
            SearchRootStatus.Ready => Loc.F("✓ '{0}' ready: {1:N0} items indexed in {2:0.2} s.", e.RootName, e.ProcessedItems, e.ElapsedMilliseconds / 1000.0),
            SearchRootStatus.Unavailable => Loc.F("⚠ '{0}' unavailable ({1}).", e.RootName, e.ErrorMessage),
            SearchRootStatus.Error => Loc.F("✕ Error indexing '{0}': {1}", e.RootName, e.ErrorMessage),
            _ => FeedbackMessage
        };

        if (e.Status is SearchRootStatus.Ready or SearchRootStatus.Unavailable or SearchRootStatus.Error)
        {
            // Clear the badge immediately — don't wait on the async reload, which can
            // race a queued progress event or silently fail and leave "Syncing" stuck
            var doneRoot = Roots.FirstOrDefault(r => r.Id == e.RootId);
            if (doneRoot is not null)
            {
                doneRoot.Status = e.Status;
                doneRoot.ErrorMessage = e.ErrorMessage;
                doneRoot.RefreshDisplay();
            }

            _ = LoadRootsAsync();
        }
        else if (e.Status is SearchRootStatus.Scanning or SearchRootStatus.Syncing)
        {
            // Mutate in place + notify — the status pill updates live without any
            // container teardown, so the row never collapses or shifts neighbors
            var root = Roots.FirstOrDefault(r => r.Id == e.RootId);
            if (root is not null)
            {
                root.Status = e.Status;
                root.ErrorMessage = e.ErrorMessage;
                root.IndexedItemCount = Math.Max(root.IndexedItemCount, e.ProcessedItems);
                root.RefreshDisplay();
            }
            else
            {
                // Card not loaded yet (e.g. startup sync) — reload so the badge
                // picks up the persisted Syncing status instead of staying stale
                _ = LoadRootsAsync();
            }
        }
    }

    public Task LoadRootsAsync(CancellationToken cancellationToken = default)
        => LoadRootsCoreAsync(allowRetry: true, cancellationToken);

    private async Task LoadRootsCoreAsync(bool allowRetry, CancellationToken cancellationToken)
    {
        // A load started mid-sync snapshots 'Syncing' — if it merges after the
        // Ready reload it would overwrite the badge with stale state. Latest wins.
        var loadVersion = Interlocked.Increment(ref _rootsLoadVersion);
        var eventsAtStart = _progressEventVersion;
        var items = await _rootService.GetAllRootsAsync(cancellationToken).ConfigureAwait(true);
        if (loadVersion != _rootsLoadVersion)
        {
            return;
        }

        // Merge in place — replace only items that actually changed so a sync refresh
        // doesn't rebuild every container (flicker + stale binding events)
        for (int i = Roots.Count - 1; i >= 0; i--)
        {
            if (items.All(r => r.Id != Roots[i].Id))
            {
                Roots.RemoveAt(i);
            }
        }

        foreach (var fresh in items)
        {
            var index = -1;
            for (int i = 0; i < Roots.Count; i++)
            {
                if (Roots[i].Id == fresh.Id)
                {
                    index = i;
                    break;
                }
            }

            if (index < 0)
            {
                Roots.Add(fresh);
            }
            else if (!SameRoot(Roots[index], fresh))
            {
                // Copy fields in place — the container survives, only bound text updates
                var existing = Roots[index];
                existing.Name = fresh.Name;
                existing.Path = fresh.Path;
                existing.Enabled = fresh.Enabled;
                existing.Status = fresh.Status;
                existing.ErrorMessage = fresh.ErrorMessage;
                existing.IndexedItemCount = fresh.IndexedItemCount;
                existing.LastScanUtc = fresh.LastScanUtc;
                existing.LastSuccessfulSyncUtc = fresh.LastSuccessfulSyncUtc;
                existing.ExcludedExtensions = fresh.ExcludedExtensions;
                existing.ExcludedPrefixes = fresh.ExcludedPrefixes;
                existing.IndexContent = fresh.IndexContent;
                existing.RefreshDisplay();
            }
        }

        // Progress events landed while we read the DB — the snapshot is stale
        // (e.g. read Syncing mid-flight, merged after the Ready event). Re-read once.
        if (allowRetry && eventsAtStart != _progressEventVersion)
        {
            await LoadRootsCoreAsync(allowRetry: false, cancellationToken).ConfigureAwait(true);
        }
    }

    private static bool SameRoot(SearchRoot a, SearchRoot b) =>
        a.Name == b.Name && a.Path == b.Path && a.Enabled == b.Enabled &&
        a.Status == b.Status && a.ErrorMessage == b.ErrorMessage &&
        a.IndexedItemCount == b.IndexedItemCount &&
        a.LastScanUtc == b.LastScanUtc && a.LastSuccessfulSyncUtc == b.LastSuccessfulSyncUtc &&
        a.ExcludedExtensions == b.ExcludedExtensions && a.ExcludedPrefixes == b.ExcludedPrefixes &&
        a.IndexContent == b.IndexContent;

    [RelayCommand]
    public void BeginAddRoot()
    {
        EditingRootId = null;
        EditorName = string.Empty;
        EditorPath = string.Empty;
        EditorExcludedExtensions = string.Empty;
        EditorExcludedPrefixes = string.Empty;
        _editorIndexContentTouched = false;
        _settingIndexContentFromPath = true;
        EditorIndexContent = false;
        _settingIndexContentFromPath = false;
        IsEditorVisible = true;
        OnPropertyChanged(nameof(EditorTitle));
    }

    [RelayCommand]
    public void BeginEditRoot(SearchRoot? root)
    {
        if (root is null)
        {
            return;
        }

        EditingRootId = root.Id;
        EditorName = root.Name;
        EditorPath = root.Path;
        EditorExcludedExtensions = root.ExcludedExtensions;
        EditorExcludedPrefixes = root.ExcludedPrefixes;
        _settingIndexContentFromPath = true;
        EditorIndexContent = root.IndexContent;
        _settingIndexContentFromPath = false;
        _editorIndexContentTouched = true;
        IsEditorVisible = true;
        OnPropertyChanged(nameof(EditorTitle));
    }

    [RelayCommand]
    public void CancelEdit()
    {
        IsEditorVisible = false;
        EditingRootId = null;
        EditorName = string.Empty;
        EditorPath = string.Empty;
        EditorExcludedExtensions = string.Empty;
        EditorExcludedPrefixes = string.Empty;
    }

    private async Task ApplyIndexContentAsync(long rootId, bool indexContent, bool wasIndexingContent, CancellationToken cancellationToken)
    {
        if (_indexRepository is null || indexContent == wasIndexingContent)
        {
            return;
        }
        await _indexRepository.SetRootIndexContentAsync(rootId, indexContent, cancellationToken).ConfigureAwait(true);
        if (!indexContent)
        {
            await _indexRepository.DeleteRootContentAsync(rootId, cancellationToken).ConfigureAwait(true);
        }
        else if (_indexingCoordinator is not null)
        {
            // A sync is cheap when nothing changed, and its end queues the text pass
            _ = Task.Run(() => _indexingCoordinator.SynchronizeRootAsync(rootId, CancellationToken.None));
        }
    }

    [RelayCommand]
    public async Task SaveRootAsync(CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(EditorName) || string.IsNullOrWhiteSpace(EditorPath))
        {
            FeedbackMessage = Loc.T("Please enter both a display name and a UNC/folder path.");
            return;
        }

        try
        {
            if (EditingRootId.HasValue)
            {
                await _rootService.UpdateRootAsync(
                    EditingRootId.Value,
                    EditorName,
                    EditorPath,
                    EditorExcludedExtensions,
                    EditorExcludedPrefixes,
                    cancellationToken).ConfigureAwait(true);
                var rootId = EditingRootId.Value;
                var wasIndexingContent = Roots.FirstOrDefault(r => r.Id == rootId)?.IndexContent ?? false;
                await ApplyIndexContentAsync(rootId, EditorIndexContent, wasIndexingContent, cancellationToken).ConfigureAwait(true);
                FeedbackMessage = Loc.F("Updated location '{0}' (exclusions applied immediately).", EditorName.Trim());
                CancelEdit();
                await LoadRootsAsync(cancellationToken).ConfigureAwait(true);
            }
            else
            {
                var created = await _rootService.AddRootAsync(
                    EditorName,
                    EditorPath,
                    EditorExcludedExtensions,
                    EditorExcludedPrefixes,
                    cancellationToken).ConfigureAwait(true);
                // Set before the first scan: its end queues the text pass when this is on
                if (_indexRepository is not null)
                {
                    await _indexRepository.SetRootIndexContentAsync(created.Id, EditorIndexContent, cancellationToken).ConfigureAwait(true);
                }
                FeedbackMessage = Loc.F("⟳ Added location '{0}'. Starting background scan...", created.Name);
                CancelEdit();
                await LoadRootsAsync(cancellationToken).ConfigureAwait(true);

                if (_indexingCoordinator is not null)
                {
                    _ = Task.Run(() => _indexingCoordinator.StartInitialScanAsync(created.Id, CancellationToken.None));
                }
            }
        }
        catch (Exception ex)
        {
            FeedbackMessage = Loc.F("Could not save location: {0}", ex.Message);
        }
    }

    public async Task<(long TotalItems, double SizeMb)> OptimizeDatabaseAsync(CancellationToken cancellationToken = default)
    {
        if (_indexRepository is null)
        {
            return (0, 0);
        }

        FeedbackMessage = Loc.T("⟳ Optimizing local SQLite FTS5 index & checkpointing WAL...");
        var (totalItems, sizeMb) = await Task.Run(() => _indexRepository.OptimizeIndexAsync(cancellationToken), cancellationToken).ConfigureAwait(true);
        await LoadRootsAsync(cancellationToken).ConfigureAwait(true);
        FeedbackMessage = Loc.F("✓ Optimized local FTS5 index: {0:N0} items · {1:0.2} MB on disk.", totalItems, sizeMb);
        return (totalItems, sizeMb);
    }

    public void UpdatePeriodicSyncInterval(int minutes)
    {
        if (_indexingCoordinator is null)
        {
            return;
        }

        if (minutes <= 0)
        {
            _indexingCoordinator.StopPeriodicSync();
            FeedbackMessage = Loc.T("Background auto-sync set to Manual only.");
        }
        else
        {
            _indexingCoordinator.StartPeriodicSync(TimeSpan.FromMinutes(minutes));
            FeedbackMessage = Loc.F("Background auto-sync interval set to every {0} minutes.", minutes);
        }
    }

    public async Task SetRootEnabledAsync(long rootId, bool enabled, CancellationToken cancellationToken = default)
    {
        // Rule 7 & 16: Disabling a root excludes from global search and never deletes its local index
        await _rootService.SetRootEnabledAsync(rootId, enabled, cancellationToken).ConfigureAwait(true);

        // Update the item in place instead of rebuilding the collection — a full
        // Clear/Add rebinds every container and visually snaps the toggle back
        for (int i = 0; i < Roots.Count; i++)
        {
            if (Roots[i].Id == rootId)
            {
                Roots[i].Enabled = enabled;
                Roots[i].RefreshDisplay();
                break;
            }
        }
        FeedbackMessage = enabled
            ? Loc.T("Location enabled for global search (existing local index active immediately).")
            : Loc.T("Location disabled for global search (local index preserved).");
    }

    [RelayCommand]
    public async Task TestRootAsync(SearchRoot? root, CancellationToken cancellationToken = default)
    {
        if (root is null)
        {
            return;
        }

        FeedbackMessage = Loc.F("Testing accessibility for '{0}' ({1})...", root.Name, root.Path);
        var (accessible, errorMessage) = await _rootService.TestRootAccessibilityAsync(root.Id, cancellationToken).ConfigureAwait(true);
        await LoadRootsAsync(cancellationToken).ConfigureAwait(true);

        FeedbackMessage = accessible
            ? Loc.F("✓ '{0}' is accessible.", root.Name)
            : Loc.F("⚠ '{0}' is unavailable ({1}). Local index preserved.", root.Name, errorMessage);
    }

    [RelayCommand]
    public async Task SynchronizeRootAsync(SearchRoot? root, CancellationToken cancellationToken = default)
    {
        if (root is null)
        {
            return;
        }

        if (_indexingCoordinator is not null)
        {
            IsBusyIndexing = true;
            FeedbackMessage = Loc.F("⟳ Synchronizing '{0}' ({1})...", root.Name, root.Path);
            await Task.Run(() => _indexingCoordinator.SynchronizeRootAsync(root.Id, cancellationToken), cancellationToken).ConfigureAwait(true);
        }
        else
        {
            await _rootService.UpdateRootStatusAsync(
                root.Id,
                SearchRootStatus.Ready,
                errorMessage: null,
                lastSyncUtc: DateTime.UtcNow,
                cancellationToken: cancellationToken).ConfigureAwait(true);
            FeedbackMessage = Loc.F("Synchronize requested for '{0}'.", root.Name);
        }

        await LoadRootsAsync(cancellationToken).ConfigureAwait(true);
    }

    [RelayCommand]
    public async Task RebuildRootAsync(SearchRoot? root, CancellationToken cancellationToken = default)
    {
        if (root is null)
        {
            return;
        }

        if (_indexingCoordinator is not null)
        {
            IsBusyIndexing = true;
            FeedbackMessage = Loc.F("⟳ Rebuilding local index for '{0}' ({1})...", root.Name, root.Path);
            await Task.Run(() => _indexingCoordinator.RebuildRootIndexAsync(root.Id, cancellationToken), cancellationToken).ConfigureAwait(true);
        }
        else
        {
            await _rootService.UpdateRootStatusAsync(
                root.Id,
                SearchRootStatus.Ready,
                errorMessage: null,
                lastScanUtc: DateTime.UtcNow,
                lastSyncUtc: DateTime.UtcNow,
                cancellationToken: cancellationToken).ConfigureAwait(true);
            FeedbackMessage = Loc.F("Rebuild requested for '{0}'.", root.Name);
        }

        await LoadRootsAsync(cancellationToken).ConfigureAwait(true);
    }

    [RelayCommand]
    public async Task RemoveRootAsync(SearchRoot? root, CancellationToken cancellationToken = default)
    {
        if (root is null)
        {
            return;
        }

        var removedName = root.Name;
        // Rule 6: Removing a root removes only local index/configuration. Never delete source files.
        await _rootService.RemoveRootAsync(root.Id, cancellationToken).ConfigureAwait(true);
        await LoadRootsAsync(cancellationToken).ConfigureAwait(true);
        FeedbackMessage = Loc.F("Removed '{0}' from local configuration and index (network files untouched).", removedName);
    }
}
