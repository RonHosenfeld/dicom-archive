using Azure.Storage.Blobs;
using DicomArchive.Server.Data;
using Microsoft.EntityFrameworkCore;

namespace DicomArchive.Server.Services;

/// <summary>
/// Resolves <c>storage_locations</c> rows to <see cref="IBlobStore"/>s. Cached; reloaded from
/// the database when an unknown id is requested (at most every 30 s) or after an edit.
///
/// The location flagged <c>config_managed</c> (seeded as "default" on first start) takes its
/// backend from server configuration — <c>STORAGE_BACKEND</c>, <c>LOCAL_STORAGE_PATH</c>,
/// <c>AZURE_CONTAINER</c> — exactly as before per-location storage existed, so existing
/// installs and their settings files keep working unchanged.
/// </summary>
public sealed class StorageLocationRegistry(
    IServiceScopeFactory scopes, IConfiguration config, ILogger<StorageLocationRegistry> logger)
{
    private static readonly TimeSpan MissReloadInterval = TimeSpan.FromSeconds(30);

    public sealed record Entry(StorageLocation Location, IBlobStore Store)
    {
        /// <summary>New instances may be written here.</summary>
        public bool Writable => Location.Status == StorageLocationStatus.Active;
    }

    private volatile Dictionary<int, Entry> _byId = [];
    private volatile Entry? _default;
    private DateTime _lastReload = DateTime.MinValue;
    private readonly Lock _gate = new();

    /// <summary>The default location (used for instances with no location, and as the agent fallback).</summary>
    public Entry Default
    {
        get
        {
            if (_default is null) Reload();
            return _default ?? throw new InvalidOperationException("No default storage location is configured");
        }
    }

    /// <summary>Location by id; null id means the default location.</summary>
    public Entry Get(int? id)
    {
        if (id is null) return Default;
        if (_byId.TryGetValue(id.Value, out var e)) return e;
        lock (_gate)
        {
            if (DateTime.UtcNow - _lastReload > MissReloadInterval)
                Reload();
        }
        return _byId.TryGetValue(id.Value, out e) ? e
            : throw new InvalidOperationException($"Storage location {id} does not exist");
    }

    public IReadOnlyCollection<Entry> All
    {
        get
        {
            if (_byId.Count == 0) Reload();
            return _byId.Values;
        }
    }

    public void Reload()
    {
        lock (_gate)
        {
            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ArchiveDbContext>();
            var rows = db.StorageLocations.AsNoTracking().ToList();
            var map = new Dictionary<int, Entry>();
            foreach (var row in rows)
            {
                if (row.ConfigManaged) ApplyConfig(row);
                try
                {
                    map[row.Id] = new Entry(row, CreateStore(row));
                }
                catch (Exception ex)
                {
                    logger.LogError("Storage location '{Name}' is misconfigured: {Error}", row.Name, ex.Message);
                }
            }
            _byId = map;
            _default = map.Values.FirstOrDefault(e => e.Location.IsDefault);
            _lastReload = DateTime.UtcNow;
            logger.LogDebug("Loaded {Count} storage location(s)", map.Count);
        }
    }

    /// <summary>Overlays the config-driven backend onto the config-managed location.</summary>
    private void ApplyConfig(StorageLocation row)
    {
        row.Kind = (config["STORAGE_BACKEND"] ?? "local").Trim().ToLowerInvariant();
        row.RootPath = Path.GetFullPath(config["LOCAL_STORAGE_PATH"] ?? "./received");
        row.AzureContainer = config["AZURE_CONTAINER"] ?? "dicom-files";
        row.ConnectionKey = null;
    }

    private IBlobStore CreateStore(StorageLocation loc)
    {
        var readOnly = loc.Status == StorageLocationStatus.Retired;
        return loc.Kind switch
        {
            StorageLocationKind.Local => new LocalBlobStore(
                loc.RootPath ?? throw new InvalidOperationException("root_path is required for a local location"),
                readOnly),
            StorageLocationKind.Azure => new AzureBlobStore(
                () => CreateContainerClient(loc.ConnectionKey,
                    loc.AzureContainer ?? throw new InvalidOperationException("azure_container is required")),
                readOnly),
            "s3" => throw new NotSupportedException("S3 storage is not implemented"),
            _ => throw new InvalidOperationException($"Unknown storage kind '{loc.Kind}'"),
        };
    }

    /// <summary>
    /// Connection strings are never stored in the database: a location names the
    /// configuration key that holds one (a ConnectionStrings entry or a plain setting).
    /// No key = the server's default Azure connection.
    /// </summary>
    public BlobContainerClient CreateContainerClient(string? connectionKey, string container)
    {
        var connectionString = ResolveAzureConnectionString(connectionKey)
            ?? throw new InvalidOperationException(connectionKey is null
                ? "Azure storage requires ConnectionStrings:blobs or AZURE_STORAGE_CONNECTION_STRING"
                : $"Azure connection setting '{connectionKey}' is not configured on the server");

        // Strip ";ContainerName=..." appended by Aspire blob resource references
        connectionString = string.Join(';',
            connectionString.Split(';')
                .Where(p => !p.StartsWith("ContainerName=", StringComparison.OrdinalIgnoreCase)));

        return new BlobServiceClient(connectionString).GetBlobContainerClient(container);
    }

    public string? ResolveAzureConnectionString(string? connectionKey) =>
        connectionKey is null
            ? config.GetConnectionString("blobs") ?? config["AZURE_STORAGE_CONNECTION_STRING"]
            : config.GetConnectionString(connectionKey) ?? config[connectionKey];

    /// <summary>
    /// Creates the config-managed default location on first start of an upgraded or new
    /// install, and assigns pre-existing instances to it (batched; resumable).
    /// </summary>
    public static async Task SeedAsync(ArchiveDbContext db, ILogger logger, CancellationToken ct = default)
    {
        await db.Database.ExecuteSqlRawAsync("""
            INSERT INTO storage_locations (name, kind, role, status, is_default, config_managed, description)
            SELECT 'default', 'local', 'archive', 'active', TRUE, TRUE,
                   'Server storage from STORAGE_BACKEND / LOCAL_STORAGE_PATH / AZURE_CONTAINER'
            WHERE NOT EXISTS (SELECT 1 FROM storage_locations WHERE is_default)
            ON CONFLICT (name) DO NOTHING
            """, ct);

        // Pin every pre-existing archive instance to the default location, so that later
        // changing which location is the default never re-points existing files.
        // volume:// keys (bulk import, cataloged in place) keep a NULL location.
        long total = 0;
        while (true)
        {
            var n = await db.Database.ExecuteSqlRawAsync("""
                UPDATE instances SET storage_location_id = (SELECT id FROM storage_locations WHERE is_default)
                WHERE id IN (SELECT id FROM instances
                             WHERE storage_location_id IS NULL AND blob_key NOT LIKE 'volume://%'
                             LIMIT 50000)
                """, ct);
            total += n;
            if (n == 0) break;
            logger.LogInformation("Storage locations: assigned {Total} existing instance(s) to the default location…", total);
        }
    }
}
