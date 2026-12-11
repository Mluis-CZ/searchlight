using Searchlight.Core.Models;
using Searchlight.Core.Services;
using Searchlight.Core.ViewModels;
using Xunit;

namespace Searchlight.Tests;

/// <summary>
/// Regression: a LoadRootsAsync started mid-sync snapshots Status=Syncing and can
/// merge after the terminal Ready event. The card must still converge to Ready.
/// </summary>
public sealed class RootStatusRaceTests
{
    private sealed class FakeCoordinator : IIndexingCoordinator
    {
        public event EventHandler<IndexingProgressEventArgs>? IndexingProgressChanged;

        public void Raise(long rootId, string rootName, long items, SearchRootStatus status, double elapsedMs = 0, long sequence = 1)
            => IndexingProgressChanged?.Invoke(this,
                new IndexingProgressEventArgs(rootId, rootName, items, status, elapsedMs, null, sequence));

        public void EnqueueChange(FileChangeEvent changeEvent) { }
        public void StartPeriodicSync(TimeSpan? interval = null) { }
        public void StopPeriodicSync() { }
        public Task StartInitialScanAsync(long rootId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task SynchronizeRootAsync(long rootId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task SynchronizeAllEnabledRootsAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task RebuildRootIndexAsync(long rootId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task ReconcileStaleItemAsync(long rootId, string fullPath, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public void Dispose() { }
    }

    /// <summary>
    /// Models the DB honestly: GetAllRootsAsync returns the CURRENT committed state.
    /// SimulatedSync writes the new status to the "DB" inside the read, mirroring how
    /// the coordinator commits Ready before raising the terminal event.
    /// </summary>
    private sealed class FakeRootService : ISearchRootService
    {
        private SearchRoot _row;

        public event EventHandler? RootsChanged;
        public Func<Task>? InsideGetAllRoots { get; set; }

        public FakeRootService(SearchRoot row) => _row = row;

        public void SetDbRow(SearchRoot row) => _row = row;

        public async Task<IReadOnlyList<SearchRoot>> GetAllRootsAsync(CancellationToken cancellationToken = default)
        {
            if (InsideGetAllRoots is not null)
            {
                await InsideGetAllRoots();
            }
            await Task.Yield();
            return new[] { _row };
        }

        public Task<IReadOnlyList<SearchRoot>> GetEnabledRootsAsync(CancellationToken cancellationToken = default)
            => GetAllRootsAsync(cancellationToken);
        public Task<SearchRoot> AddRootAsync(string name, string uncPath, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<SearchRoot> AddRootAsync(string name, string uncPath, string excludedExtensions, string excludedPrefixes, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task UpdateRootAsync(long rootId, string name, string uncPath, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task UpdateRootAsync(long rootId, string name, string uncPath, string excludedExtensions, string excludedPrefixes, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task SetRootEnabledAsync(long rootId, bool enabled, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task UpdateRootStatusAsync(long rootId, SearchRootStatus status, string? errorMessage = null, DateTime? lastScanUtc = null, DateTime? lastSyncUtc = null, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<(bool IsAccessible, string? ErrorMessage)> TestRootAccessibilityAsync(long rootId, CancellationToken cancellationToken = default) => Task.FromResult((true, (string?)null));
        public Task RemoveRootAsync(long rootId, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    }

    private static SearchRoot MakeRoot(long id, SearchRootStatus status, long count = 853667, DateTime? lastSync = null) => new()
    {
        Id = id,
        Name = "Home",
        Path = @"C:\Users\alex",
        Enabled = true,
        Status = status,
        IndexedItemCount = count,
        LastSuccessfulSyncUtc = lastSync
    };

    [Fact]
    public async Task LoadStartedMidSync_ConvergesToReady()
    {
        var coordinator = new FakeCoordinator();
        var lastSync = new DateTime(2026, 10, 29, 21, 3, 0, DateTimeKind.Utc);
        var service = new FakeRootService(MakeRoot(5, SearchRootStatus.Syncing));

        var vm = new RootManagementViewModel(service, coordinator);
        await vm.LoadRootsAsync();
        var card = Assert.Single(vm.Roots);
        Assert.Equal(SearchRootStatus.Syncing, card.Status);

        // Next load's DB read commits Ready (like the coordinator does) before raising
        // the terminal event — exactly the production ordering.
        var fired = false;
        service.InsideGetAllRoots = () =>
        {
            if (!fired)
            {
                fired = true;
                service.SetDbRow(MakeRoot(5, SearchRootStatus.Ready, 853720, lastSync));
                coordinator.Raise(5, "Home", 853720, SearchRootStatus.Ready, 122000, sequence: 10);
            }
            return Task.CompletedTask;
        };

        await vm.LoadRootsAsync();
        service.InsideGetAllRoots = null;
        await Task.Delay(50);

        Assert.Equal(SearchRootStatus.Ready, card.Status);
        Assert.Equal(853720, card.IndexedItemCount);
        Assert.Equal(lastSync, card.LastSuccessfulSyncUtc);
    }

    [Fact]
    public async Task OutOfOrderSyncingEvent_IsDroppedAfterReady()
    {
        var coordinator = new FakeCoordinator();
        var service = new FakeRootService(MakeRoot(5, SearchRootStatus.Ready));
        var vm = new RootManagementViewModel(service, coordinator);
        await vm.LoadRootsAsync();
        var card = Assert.Single(vm.Roots);

        coordinator.Raise(5, "Home", 100, SearchRootStatus.Syncing, 5000, sequence: 8);
        coordinator.Raise(5, "Home", 853720, SearchRootStatus.Ready, 122000, sequence: 10);
        // A stale Syncing event (lower sequence) must be dropped
        coordinator.Raise(5, "Home", 50, SearchRootStatus.Syncing, 3000, sequence: 7);

        Assert.Equal(SearchRootStatus.Ready, card.Status);
    }
}
