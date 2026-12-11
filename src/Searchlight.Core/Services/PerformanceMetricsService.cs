namespace Searchlight.Core.Services;

public sealed record PerformanceSnapshot(
    long TotalIndexedItems,
    long DatabaseSizeBytes,
    long ManagedMemoryBytes,
    double LastSearchLatencyMs,
    double LastIndexingThroughputFilesPerSecond);

public sealed class PerformanceMetricsService
{
    private readonly ISQLiteIndexRepository _indexRepository;

    public double LastSearchLatencyMs { get; private set; }
    public double LastIndexingThroughputFilesPerSecond { get; private set; }

    public PerformanceMetricsService(ISQLiteIndexRepository indexRepository)
    {
        ArgumentNullException.ThrowIfNull(indexRepository);
        _indexRepository = indexRepository;
    }

    public void RecordSearchLatency(double latencyMs)
    {
        LastSearchLatencyMs = latencyMs;
    }

    public void RecordIndexingRun(long processedItems, double elapsedMilliseconds)
    {
        if (elapsedMilliseconds > 0 && processedItems > 0)
        {
            LastIndexingThroughputFilesPerSecond = processedItems / (elapsedMilliseconds / 1000.0);
        }
    }

    public async Task<PerformanceSnapshot> CaptureSnapshotAsync(CancellationToken cancellationToken = default)
    {
        var totalIndexed = await _indexRepository.GetIndexedItemCountAsync(null, cancellationToken).ConfigureAwait(false);
        var dbSize = GetDatabaseFootprintBytes(_indexRepository.DatabasePath);
        var managedMemory = GC.GetTotalMemory(forceFullCollection: false);

        return new PerformanceSnapshot(
            totalIndexed,
            dbSize,
            managedMemory,
            LastSearchLatencyMs,
            LastIndexingThroughputFilesPerSecond);
    }

    public static long GetDatabaseFootprintBytes(string dbPath)
    {
        if (string.IsNullOrWhiteSpace(dbPath))
        {
            return 0;
        }

        long total = 0;
        foreach (var suffix in new[] { "", "-wal", "-shm" })
        {
            var path = dbPath + suffix;
            if (File.Exists(path))
            {
                try
                {
                    total += new FileInfo(path).Length;
                }
                catch
                {
                }
            }
        }

        return total;
    }
}
