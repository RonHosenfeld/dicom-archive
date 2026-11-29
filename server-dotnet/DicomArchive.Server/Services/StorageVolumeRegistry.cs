using DicomArchive.Server.Data;
using Microsoft.EntityFrameworkCore;

namespace DicomArchive.Server.Services;

/// <summary>
/// Maps storage-volume names to root directories for blob keys of the form
/// <c>volume://NAME/relative/path</c> — files cataloged in place by the bulk importer.
/// Cached; reloaded from the database when an unknown name is requested (at most
/// every 30 s) or when a volume is registered.
/// </summary>
public sealed class StorageVolumeRegistry(IServiceScopeFactory scopes, ILogger<StorageVolumeRegistry> logger)
{
    public const string Scheme = "volume://";
    private static readonly TimeSpan MissReloadInterval = TimeSpan.FromSeconds(30);

    private volatile Dictionary<string, string> _roots = new(StringComparer.OrdinalIgnoreCase);
    private DateTime _lastReload = DateTime.MinValue;
    private readonly Lock _gate = new();

    public static bool IsVolumeKey(string blobKey) =>
        blobKey.StartsWith(Scheme, StringComparison.Ordinal);

    public static string MakeKey(string volumeName, string relativePath) =>
        $"{Scheme}{volumeName}/{relativePath.Replace('\\', '/').TrimStart('/')}";

    public static bool TryParseKey(string blobKey, out string volumeName, out string relativePath)
    {
        volumeName = relativePath = "";
        if (!IsVolumeKey(blobKey)) return false;
        var rest = blobKey[Scheme.Length..];
        var slash = rest.IndexOf('/');
        if (slash <= 0) return false;
        volumeName = rest[..slash];
        relativePath = rest[(slash + 1)..];
        return true;
    }

    /// <summary>Absolute path for a volume key, guaranteed to stay inside the volume root.</summary>
    public string ResolvePath(string blobKey)
    {
        if (!TryParseKey(blobKey, out var name, out var rel))
            throw new ArgumentException($"Not a volume blob key: {blobKey}");

        var root = GetRoot(name)
            ?? throw new FileNotFoundException($"Storage volume '{name}' is not registered (blob {blobKey})");

        var full = Path.GetFullPath(Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar)));
        var rootWithSep = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
        if (!full.StartsWith(rootWithSep, StringComparison.Ordinal))
            throw new UnauthorizedAccessException($"Blob key escapes its volume root: {blobKey}");
        return full;
    }

    public string? GetRoot(string name)
    {
        if (_roots.TryGetValue(name, out var root)) return root;
        lock (_gate)
        {
            if (DateTime.UtcNow - _lastReload > MissReloadInterval)
                Reload();
        }
        return _roots.TryGetValue(name, out root) ? root : null;
    }

    public void Reload()
    {
        lock (_gate)
        {
            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ArchiveDbContext>();
            _roots = db.StorageVolumes.AsNoTracking()
                .ToDictionary(v => v.Name, v => Path.GetFullPath(v.RootPath), StringComparer.OrdinalIgnoreCase);
            _lastReload = DateTime.UtcNow;
            logger.LogDebug("Loaded {Count} storage volume(s)", _roots.Count);
        }
    }
}
