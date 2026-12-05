using System.Security.Cryptography;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;

namespace DicomArchive.Server.Services;

/// <summary>Result of a write probe against a storage location.</summary>
public sealed record StorageProbe(bool Writable, long? FreeBytes, long? TotalBytes, string? Error);

/// <summary>
/// One physical storage location (a filesystem / NAS root, or an Azure container).
/// Keys are relative paths with '/' separators.
/// </summary>
public interface IBlobStore
{
    string Kind { get; }

    /// <summary>
    /// Writes the stream to <paramref name="key"/>, hashing what is received. The blob is only
    /// committed when the bytes match the expected SHA-256 / length (when supplied); otherwise
    /// <see cref="BlobIntegrityException"/> is thrown and nothing is left behind.
    /// </summary>
    Task<StoredBlob> WriteAsync(string key, Stream body, string? expectedSha256, long? expectedBytes, CancellationToken ct);

    /// <summary>Opens the blob for sequential reading. Throws <see cref="FileNotFoundException"/> if missing.</summary>
    Task<(Stream Stream, long? Length)> OpenReadAsync(string key, CancellationToken ct);

    /// <summary>Absolute path when the blob is a file on local disk and exists; else null.</summary>
    string? TryGetLocalPath(string key);

    Task<bool> ExistsAsync(string key, CancellationToken ct);

    /// <summary>Deletes the blob; returns false if it did not exist.</summary>
    Task<bool> DeleteAsync(string key, CancellationToken ct);

    Task DownloadToFileAsync(string key, string destPath, CancellationToken ct);

    /// <summary>Permanent URI of the blob (file path or blob URL), for display / audit.</summary>
    string GetUri(string key);

    /// <summary>A time-limited direct read URL (Azure SAS), or null when the backend has none.</summary>
    (string Url, DateTime ExpiresAt)? TryGenerateReadUrl(string key, TimeSpan ttl);

    /// <summary>Write probe plus free / total space where the backend can report it.</summary>
    Task<StorageProbe> ProbeAsync(CancellationToken ct);
}

internal static class BlobVerify
{
    public static StoredBlob Check(string key, HashingReadStream hashing, string? expectedSha256, long? expectedBytes)
    {
        var actual = hashing.GetHashHex();
        if (expectedBytes is > 0 && hashing.BytesRead != expectedBytes)
            throw new BlobIntegrityException(
                $"Size mismatch for {key}: received {hashing.BytesRead} bytes, expected {expectedBytes}");
        if (!string.IsNullOrEmpty(expectedSha256) &&
            !string.Equals(actual, expectedSha256, StringComparison.OrdinalIgnoreCase))
            throw new BlobIntegrityException(
                $"SHA-256 mismatch for {key}: received {actual}, expected {expectedSha256}");
        return new StoredBlob(actual, hashing.BytesRead);
    }
}

/// <summary>Filesystem / NAS (UNC) storage rooted at one directory.</summary>
public sealed class LocalBlobStore(string root, bool readOnly = false) : IBlobStore
{
    public string Root { get; } = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
    public string Kind => "local";

    /// <summary>Absolute path for a key, guaranteed to stay inside the root.</summary>
    public string ResolvePath(string key)
    {
        var full = Path.GetFullPath(Path.Combine(Root, key.Replace('/', Path.DirectorySeparatorChar).TrimStart(Path.DirectorySeparatorChar)));
        if (!full.StartsWith(Root + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new UnauthorizedAccessException($"Blob key escapes its storage root: {key}");
        return full;
    }

    /// <summary>
    /// Bytes go to a uniquely named ".partial" file in the target directory, are fsync'd,
    /// verified, then atomically renamed over the final path — a crash or a bad upload can
    /// never leave a truncated .dcm in place.
    /// </summary>
    public async Task<StoredBlob> WriteAsync(string key, Stream body, string? expectedSha256, long? expectedBytes, CancellationToken ct)
    {
        if (readOnly) throw new InvalidOperationException($"Storage is read-only: {Root}");
        using var hashing = new HashingReadStream(body);
        var dest = ResolvePath(key);
        Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
        var partial = $"{dest}.{Guid.NewGuid():N}.partial";
        try
        {
            await using (var fs = new FileStream(partial, FileMode.CreateNew, FileAccess.Write,
                             FileShare.None, bufferSize: 1 << 20, FileOptions.Asynchronous))
            {
                await hashing.CopyToAsync(fs, 1 << 20, ct);
                await fs.FlushAsync(ct);
                fs.Flush(flushToDisk: true);   // durable before we report success
            }

            var stored = BlobVerify.Check(key, hashing, expectedSha256, expectedBytes);
            File.Move(partial, dest, overwrite: true);   // atomic on the same filesystem
            return stored;
        }
        finally
        {
            if (File.Exists(partial))
                try { File.Delete(partial); } catch { /* best effort */ }
        }
    }

    public Task<(Stream Stream, long? Length)> OpenReadAsync(string key, CancellationToken ct)
    {
        var path = ResolvePath(key);
        if (!File.Exists(path))
            throw new FileNotFoundException($"Blob not found: {path}");
        // FileShare.Delete: an atomic re-ingest (rename over this path) never blocks on readers.
        var fs = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.Read | FileShare.Delete, 1 << 16,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        return Task.FromResult<(Stream, long?)>((fs, fs.Length));
    }

    public string? TryGetLocalPath(string key)
    {
        var path = ResolvePath(key);
        return File.Exists(path) ? path : null;
    }

    public Task<bool> ExistsAsync(string key, CancellationToken ct) => Task.FromResult(File.Exists(ResolvePath(key)));

    public Task<bool> DeleteAsync(string key, CancellationToken ct)
    {
        if (readOnly) throw new InvalidOperationException($"Storage is read-only: {Root}");
        var path = ResolvePath(key);
        if (!File.Exists(path)) return Task.FromResult(false);
        File.Delete(path);
        // Tidy empty parent directories up to (not including) the root; best effort.
        try
        {
            var dir = Path.GetDirectoryName(path);
            while (dir is not null && dir.Length > Root.Length && !Directory.EnumerateFileSystemEntries(dir).Any())
            {
                Directory.Delete(dir);
                dir = Path.GetDirectoryName(dir);
            }
        }
        catch { /* concurrent writer or permissions: leave the directory */ }
        return Task.FromResult(true);
    }

    public Task DownloadToFileAsync(string key, string destPath, CancellationToken ct)
    {
        var src = ResolvePath(key);
        if (!File.Exists(src))
            throw new FileNotFoundException($"Blob not found: {src}");
        File.Copy(src, destPath, overwrite: true);
        return Task.CompletedTask;
    }

    public string GetUri(string key) => ResolvePath(key);

    public (string Url, DateTime ExpiresAt)? TryGenerateReadUrl(string key, TimeSpan ttl) => null;

    public async Task<StorageProbe> ProbeAsync(CancellationToken ct)
    {
        long? free = null, total = null;
        string? error = null;
        var writable = false;
        try
        {
            Directory.CreateDirectory(Root);
            if (!readOnly)
            {
                var probe = Path.Combine(Root, $".healthcheck-{Environment.MachineName}-{Guid.NewGuid():N}");
                await File.WriteAllTextAsync(probe, "ok", ct);
                File.Delete(probe);
                writable = true;
            }
        }
        catch (Exception ex) { error = $"{ex.GetType().Name}: {ex.Message}"; }

        try
        {
            // Works for local drives, mount points and (on Windows) UNC shares.
            var drive = new DriveInfo(Root);
            free = drive.AvailableFreeSpace;
            total = drive.TotalSize;
        }
        catch { /* not reportable for this path */ }

        return new StorageProbe(writable, free, total, error);
    }
}

/// <summary>Azure Blob Storage container.</summary>
public sealed class AzureBlobStore(Func<BlobContainerClient> containerFactory, bool readOnly = false) : IBlobStore
{
    private readonly Lazy<BlobContainerClient> _container = new(() =>
    {
        var c = containerFactory();
        c.CreateIfNotExists();
        return c;
    }, LazyThreadSafetyMode.ExecutionAndPublication);

    public string Kind => "azure";
    public BlobContainerClient Container => _container.Value;

    public async Task<StoredBlob> WriteAsync(string key, Stream body, string? expectedSha256, long? expectedBytes, CancellationToken ct)
    {
        if (readOnly) throw new InvalidOperationException("Storage is read-only");
        // Block blob uploads are committed atomically by the service, so readers never see a
        // partial blob. We still verify the bytes and remove the blob if they do not match.
        using var hashing = new HashingReadStream(body);
        var blobClient = Container.GetBlobClient(key);
        await blobClient.UploadAsync(hashing, overwrite: true, ct);
        try
        {
            return BlobVerify.Check(key, hashing, expectedSha256, expectedBytes);
        }
        catch (BlobIntegrityException)
        {
            await blobClient.DeleteIfExistsAsync(cancellationToken: CancellationToken.None);
            throw;
        }
    }

    public async Task<(Stream Stream, long? Length)> OpenReadAsync(string key, CancellationToken ct)
    {
        var blob = Container.GetBlobClient(key);
        try
        {
            var props = await blob.GetPropertiesAsync(cancellationToken: ct);
            var stream = await blob.OpenReadAsync(cancellationToken: ct);
            return (stream, props.Value.ContentLength);
        }
        catch (Azure.RequestFailedException ex) when (ex.Status == 404)
        {
            throw new FileNotFoundException($"Azure blob not found: {key}", ex);
        }
    }

    public string? TryGetLocalPath(string key) => null;

    public async Task<bool> ExistsAsync(string key, CancellationToken ct) =>
        (await Container.GetBlobClient(key).ExistsAsync(ct)).Value;

    public async Task<bool> DeleteAsync(string key, CancellationToken ct)
    {
        if (readOnly) throw new InvalidOperationException("Storage is read-only");
        return (await Container.GetBlobClient(key).DeleteIfExistsAsync(DeleteSnapshotsOption.IncludeSnapshots, cancellationToken: ct)).Value;
    }

    public async Task DownloadToFileAsync(string key, string destPath, CancellationToken ct)
    {
        var blobClient = Container.GetBlobClient(key);
        try
        {
            await using var stream = File.Create(destPath);
            await blobClient.DownloadToAsync(stream, ct);
        }
        catch (Azure.RequestFailedException ex) when (ex.Status == 404)
        {
            try { File.Delete(destPath); } catch { /* best effort */ }
            throw new FileNotFoundException($"Azure blob not found: {key}", ex);
        }
    }

    public string GetUri(string key) => Container.GetBlobClient(key).Uri.ToString();

    public (string Url, DateTime ExpiresAt)? TryGenerateReadUrl(string key, TimeSpan ttl)
    {
        var blobClient = Container.GetBlobClient(key);
        if (!blobClient.CanGenerateSasUri) return null;   // e.g. token credential without a key
        var expiry = DateTimeOffset.UtcNow.Add(ttl);
        var sas = new Azure.Storage.Sas.BlobSasBuilder
        {
            BlobContainerName = Container.Name,
            BlobName          = key,
            Resource          = "b",
            ExpiresOn         = expiry,
        };
        sas.SetPermissions(Azure.Storage.Sas.BlobSasPermissions.Read);
        return (blobClient.GenerateSasUri(sas).ToString(), expiry.UtcDateTime);
    }

    public async Task<StorageProbe> ProbeAsync(CancellationToken ct)
    {
        try
        {
            var blob = Container.GetBlobClient($".healthcheck/{Environment.MachineName}-{Guid.NewGuid():N}");
            if (!readOnly)
            {
                await blob.UploadAsync(BinaryData.FromString("ok"), overwrite: true, ct);
                await blob.DeleteIfExistsAsync(cancellationToken: ct);
            }
            else
            {
                await Container.GetPropertiesAsync(cancellationToken: ct);
            }
            return new StorageProbe(!readOnly, null, null, null);
        }
        catch (Exception ex)
        {
            return new StorageProbe(false, null, null, $"{ex.GetType().Name}: {ex.Message}");
        }
    }
}

/// <summary>
/// Read-only pass-through stream that hashes (SHA-256) and counts every byte read,
/// so the server verifies exactly what it wrote without a second pass over the file.
/// </summary>
internal sealed class HashingReadStream(Stream inner) : Stream
{
    private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

    public long BytesRead { get; private set; }

    public string GetHashHex() => Convert.ToHexStringLower(_hash.GetHashAndReset());

    public override int Read(byte[] buffer, int offset, int count)
        => Track(buffer.AsSpan(offset, inner.Read(buffer, offset, count)));

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
    {
        var n = await inner.ReadAsync(buffer, ct);
        return Track(buffer.Span[..n]);
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct)
        => ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();

    private int Track(ReadOnlySpan<byte> chunk)
    {
        _hash.AppendData(chunk);
        BytesRead += chunk.Length;
        return chunk.Length;
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => BytesRead; set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing) _hash.Dispose();
        base.Dispose(disposing);
    }
}
