using System.Security.Cryptography;
using System.Text;

namespace Searchlight.Core.Preview;

/// <summary>
/// Local copies of previewed files, keyed by source path + size + last-write time so reopening an
/// unchanged file is instant and a changed file is copied again. Least-recently-used copies are
/// evicted above the size cap; the copy being shown is never evicted. Copies are written to a
/// temp name and renamed on completion, so an interrupted copy is never served.
/// </summary>
public sealed class PreviewCache
{
    private const string TempSuffix = ".partial";
    private static readonly TimeSpan StaleTemp = TimeSpan.FromHours(1);

    private readonly string _dir;
    private readonly long _capBytes;
    private readonly object _gate = new();

    public PreviewCache(string dir, long capBytes)
    {
        _dir = dir;
        _capBytes = capBytes;
    }

    public string Directory => _dir;

    /// <summary>File name for a source version: a hash plus the original extension (viewers sniff by extension).</summary>
    public static string KeyFor(string path, long size, DateTime mtimeUtc, string? variant = null)
    {
        var text = $"{path.ToUpperInvariant()}|{size}|{mtimeUtc.ToUniversalTime().Ticks}|{variant}";
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)), 0, 16);
        return hash + Path.GetExtension(path);
    }

    /// <summary>The finished copy for this key (marked as just used), or null.</summary>
    public string? TryGet(string key)
    {
        var path = Path.Combine(_dir, key);
        if (!File.Exists(path))
        {
            return null;
        }
        try
        {
            File.SetLastAccessTimeUtc(path, DateTime.UtcNow); // NTFS may not track access times itself
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
        return path;
    }

    /// <summary>A fresh path to copy into; pass it to <see cref="Commit"/> once the copy is complete.</summary>
    public string NewTempPath(string key)
    {
        System.IO.Directory.CreateDirectory(_dir);
        return Path.Combine(_dir, $"{key}.{Guid.NewGuid():N}{TempSuffix}");
    }

    /// <summary>Publishes a finished copy under its key (replacing an older one) and trims the cache around it.</summary>
    public string Commit(string tempPath, string key)
    {
        var final = Path.Combine(_dir, key);
        File.Move(tempPath, final, overwrite: true);
        File.SetLastAccessTimeUtc(final, DateTime.UtcNow);
        Trim(keep: final);
        return final;
    }

    /// <summary>Evicts least-recently-used copies until under the cap (never <paramref name="keep"/>) and removes abandoned partial copies.</summary>
    public void Trim(string? keep = null)
    {
        lock (_gate)
        {
            if (!System.IO.Directory.Exists(_dir))
            {
                return;
            }
            var files = new List<FileInfo>();
            foreach (var file in new DirectoryInfo(_dir).EnumerateFiles())
            {
                if (file.Name.EndsWith(TempSuffix, StringComparison.OrdinalIgnoreCase))
                {
                    if (DateTime.UtcNow - file.LastWriteTimeUtc > StaleTemp)
                    {
                        TryDelete(file);
                    }
                    continue;
                }
                files.Add(file);
            }

            var total = files.Sum(f => f.Length);
            foreach (var file in files.OrderBy(f => f.LastAccessTimeUtc))
            {
                if (total <= _capBytes)
                {
                    break;
                }
                if (keep is not null && string.Equals(file.FullName, Path.GetFullPath(keep), StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                var length = file.Length;
                if (TryDelete(file))
                {
                    total -= length;
                }
            }
        }
    }

    private static bool TryDelete(FileInfo file)
    {
        try
        {
            file.Delete();
            return true;
        }
        catch (IOException)
        {
            return false; // still open by the viewer: retried next time
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }
}
