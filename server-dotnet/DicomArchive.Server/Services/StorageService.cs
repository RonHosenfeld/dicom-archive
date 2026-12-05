using DicomArchive.Server.Data;

namespace DicomArchive.Server.Services;

/// <summary>
/// Address of a stored blob: the storage location it lives in plus its key inside that
/// location. A null location means the default location. <c>volume://NAME/...</c> keys
/// (bulk import, cataloged in place) resolve through <see cref="StorageVolumeRegistry"/>
/// whatever the location says.
/// </summary>
public readonly record struct BlobRef(int? LocationId, string Key)
{
    public bool IsVolume => StorageVolumeRegistry.IsVolumeKey(Key);
    public override string ToString() => LocationId is null ? Key : $"[{LocationId}] {Key}";
}

public static class BlobRefExtensions
{
    public static BlobRef Blob(this Instance i) => new(i.StorageLocationId, i.BlobKey);
}

/// <summary>
/// Reads and writes DICOM blobs across storage locations (filesystem / NAS roots and
/// Azure containers, see <see cref="StorageLocationRegistry"/>) and read-only bulk-import
/// volumes.
/// </summary>
public class StorageService(
    StorageLocationRegistry locations, StorageVolumeRegistry volumes, ILogger<StorageService> logger)
{
    private static readonly TimeSpan ReadUrlTtl = TimeSpan.FromMinutes(30);

    /// <summary>The store holding <paramref name="blob"/> and the blob's key inside that store.</summary>
    private (IBlobStore Store, string Key) Resolve(BlobRef blob)
    {
        if (blob.IsVolume)
        {
            if (!StorageVolumeRegistry.TryParseKey(blob.Key, out var name, out var rel))
                throw new ArgumentException($"Malformed volume blob key: {blob.Key}");
            var root = volumes.GetRoot(name)
                ?? throw new FileNotFoundException($"Storage volume '{name}' is not registered (blob {blob.Key})");
            return (new LocalBlobStore(root, readOnly: true), rel);
        }
        return (locations.Get(blob.LocationId).Store, blob.Key);
    }

    /// <summary>
    /// Stores a blob from a request body stream (server-proxied upload). It is committed only
    /// when the received bytes match <paramref name="expectedSha256"/> / <paramref name="expectedBytes"/>
    /// (when supplied); otherwise <see cref="BlobIntegrityException"/> is thrown and nothing is left behind.
    /// </summary>
    public async Task<StoredBlob> StoreFromStreamAsync(
        BlobRef blob, Stream body,
        string? expectedSha256 = null, long? expectedBytes = null,
        CancellationToken ct = default)
    {
        if (blob.IsVolume)
            throw new InvalidOperationException($"Storage volumes are read-only: {blob.Key}");
        var loc = locations.Get(blob.LocationId);
        if (!loc.Writable)
            throw new InvalidOperationException(
                $"Storage location '{loc.Location.Name}' is {loc.Location.Status} and does not accept new files");

        var stored = await loc.Store.WriteAsync(blob.Key, body, expectedSha256, expectedBytes, ct);
        logger.LogDebug("Stored blob {Key} → {Location} ({Bytes} bytes)", blob.Key, loc.Location.Name, stored.Bytes);
        return stored;
    }

    /// <summary>
    /// Copies a blob to another location, verifying the bytes written against
    /// <paramref name="expectedSha256"/> (the indexed hash) when supplied.
    /// </summary>
    public async Task<StoredBlob> CopyAsync(BlobRef source, BlobRef target,
        string? expectedSha256, long? expectedBytes, CancellationToken ct = default)
    {
        if (target.IsVolume)
            throw new InvalidOperationException($"Storage volumes are read-only: {target.Key}");
        var dest = locations.Get(target.LocationId).Store;
        var (src, key) = Resolve(source);
        var (stream, _) = await src.OpenReadAsync(key, ct);
        await using (stream)
            return await dest.WriteAsync(target.Key, stream, expectedSha256, expectedBytes, ct);
    }

    public Task<bool> ExistsAsync(BlobRef blob, CancellationToken ct = default)
    {
        var (store, key) = Resolve(blob);
        return store.ExistsAsync(key, ct);
    }

    /// <summary>Deletes a blob. Volume blobs (cataloged in place) are never deleted.</summary>
    public Task<bool> DeleteAsync(BlobRef blob, CancellationToken ct = default)
    {
        if (blob.IsVolume)
            throw new InvalidOperationException($"Storage volumes are read-only: {blob.Key}");
        return locations.Get(blob.LocationId).Store.DeleteAsync(blob.Key, ct);
    }

    /// <summary>
    /// A time-limited read URL for a blob: an Azure SAS where the location supports it,
    /// otherwise the server-proxied instance endpoint.
    /// </summary>
    public (string Url, DateTime ExpiresAt) GenerateReadUrl(BlobRef blob, string instanceUid)
    {
        if (!blob.IsVolume && locations.Get(blob.LocationId).Store.TryGenerateReadUrl(blob.Key, ReadUrlTtl) is { } sas)
            return sas;
        return ($"/api/instances/{instanceUid}/file", DateTime.UtcNow.Add(ReadUrlTtl));
    }

    /// <summary>Permanent retrieval URI of a blob: an absolute file path or blob URL.</summary>
    public string GetBlobUri(BlobRef blob)
    {
        var (store, key) = Resolve(blob);
        return store.GetUri(key);
    }

    // ── Streaming reads (no temp copies, no buffering) ────────────────────────

    /// <summary>
    /// Absolute path of the stored blob when it is a file on local disk / NAS (null if it is
    /// remote or does not exist). Lets callers read straight from the filesystem without copying.
    /// </summary>
    public string? TryGetLocalPath(BlobRef blob)
    {
        var (store, key) = Resolve(blob);
        return store.TryGetLocalPath(key);
    }

    /// <summary>
    /// Opens the blob for sequential reading. Caller disposes the stream.
    /// Throws <see cref="FileNotFoundException"/> if the blob is missing.
    /// </summary>
    public Task<(Stream Stream, long? Length)> OpenReadAsync(BlobRef blob, CancellationToken ct = default)
    {
        var (store, key) = Resolve(blob);
        return store.OpenReadAsync(key, ct);
    }

    /// <summary>
    /// A file on local disk holding the blob, for libraries that need a path (fo-dicom).
    /// Local / NAS locations: the stored file itself, no copy. Remote locations: a temp
    /// download that is deleted when the handle is disposed.
    /// </summary>
    public async Task<LocalBlobFile> GetLocalFileAsync(BlobRef blob, CancellationToken ct = default)
    {
        var (store, key) = Resolve(blob);
        if (store is LocalBlobStore local)
        {
            var path = local.ResolvePath(key);
            return File.Exists(path)
                ? new LocalBlobFile(path, isTemporary: false)
                : throw new FileNotFoundException($"Blob not found: {path}");
        }

        var tmp = Path.Combine(Path.GetTempPath(), $"dcm_{Guid.NewGuid():N}.dcm");
        await store.DownloadToFileAsync(key, tmp, ct);
        logger.LogDebug("Fetched blob {Blob} → {Tmp}", blob, tmp);
        return new LocalBlobFile(tmp, isTemporary: true);
    }
}

/// <summary>Result of a verified blob write: the hash and length of the bytes actually stored.</summary>
public sealed record StoredBlob(string Sha256, long Bytes);

/// <summary>Thrown when received bytes do not match the declared size or SHA-256.</summary>
public sealed class BlobIntegrityException(string message) : Exception(message);

/// <summary>Path to a blob on local disk; deletes it on dispose only if it was a temp download.</summary>
public sealed class LocalBlobFile(string path, bool isTemporary) : IDisposable
{
    public string Path { get; } = path;
    public bool IsTemporary { get; } = isTemporary;

    public void Dispose()
    {
        if (IsTemporary)
            try { File.Delete(Path); } catch { /* best effort */ }
    }
}
