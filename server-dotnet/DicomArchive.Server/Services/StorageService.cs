using System.Security.Cryptography;
using Azure.Storage.Blobs;

namespace DicomArchive.Server.Services;

/// <summary>
/// Retrieves DICOM blobs from the configured storage backend into a local
/// temp file for routing. Mirrors the logic in agent/storage.py.
/// </summary>
public class StorageService(IConfiguration config, StorageVolumeRegistry volumes, ILogger<StorageService> logger)
{
    private readonly string _backend = config["STORAGE_BACKEND"] ?? "local";
    private readonly string _localBase = config["LOCAL_STORAGE_PATH"] ?? "./received";
    private readonly string _azureContainer = config["AZURE_CONTAINER"] ?? "dicom-files";
    private BlobContainerClient? _blobContainer;

    /// <summary>
    /// Generates a time-limited, path-scoped upload URL (SAS token for Azure,
    /// pre-signed URL for S3) that the edge agent uses to PUT the .dcm directly.
    /// </summary>
    public (string Url, string ExpiresAt) GenerateUploadUrl(string blobKey)
    {
        switch (_backend.ToLower())
        {
            case "azure":
                return GenerateAzureUploadUrl(blobKey);
            case "s3":
                throw new NotImplementedException(
                    "S3 pre-signed upload URLs: add AWSSDK.S3 and implement GenerateS3UploadUrl.");
            case "local":
                // Local storage: return a server-relative URL; the agent will PUT to our server.
                // In production, use Azure or S3 for direct uploads.
                var expiry = DateTime.UtcNow.AddMinutes(30);
                return ($"/blobs/{blobKey}", expiry.ToString("o"));
            default:
                throw new InvalidOperationException($"Unknown STORAGE_BACKEND: {_backend}");
        }
    }

    private (string Url, string ExpiresAt) GenerateAzureUploadUrl(string blobKey)
    {
        var container = GetBlobContainer();
        var blobClient = container.GetBlobClient(blobKey);

        var expiry = DateTimeOffset.UtcNow.AddMinutes(30);
        var sasBuilder = new Azure.Storage.Sas.BlobSasBuilder
        {
            BlobContainerName = container.Name,
            BlobName          = blobKey,
            Resource          = "b",    // blob-level
            ExpiresOn         = expiry,
        };
        sasBuilder.SetPermissions(Azure.Storage.Sas.BlobSasPermissions.Create | Azure.Storage.Sas.BlobSasPermissions.Write);

        var sasUri = blobClient.GenerateSasUri(sasBuilder);
        return (sasUri.ToString(), expiry.UtcDateTime.ToString("o"));
    }

    /// <summary>
    /// Stores a blob from a request body stream (server-proxied upload), computing
    /// SHA-256 over the bytes actually received. The blob is only committed when
    /// the received bytes match <paramref name="expectedSha256"/> (if supplied) and
    /// <paramref name="expectedBytes"/> (if supplied); otherwise
    /// <see cref="BlobIntegrityException"/> is thrown and nothing is left behind.
    ///
    /// Local backend: bytes go to a uniquely named ".partial" file in the target
    /// directory, are fsync'd, verified, then atomically renamed over the final
    /// path — a crash or a bad upload can never leave a truncated .dcm in place.
    /// </summary>
    public async Task<StoredBlob> StoreFromStreamAsync(
        string blobKey, Stream body,
        string? expectedSha256 = null, long? expectedBytes = null,
        CancellationToken ct = default)
    {
        if (StorageVolumeRegistry.IsVolumeKey(blobKey))
            throw new InvalidOperationException($"Storage volumes are read-only: {blobKey}");

        using var hashing = new HashingReadStream(body);

        switch (_backend.ToLower())
        {
            case "local":
            {
                var dest = ResolveLocalPath(blobKey);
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

                    var stored = Verify(blobKey, hashing, expectedSha256, expectedBytes);
                    File.Move(partial, dest, overwrite: true);   // atomic on the same filesystem
                    logger.LogDebug("Stored blob {Key} → {Path} ({Bytes} bytes)", blobKey, dest, stored.Bytes);
                    return stored;
                }
                finally
                {
                    if (File.Exists(partial))
                        try { File.Delete(partial); } catch { /* best effort */ }
                }
            }

            case "azure":
            {
                // Block blob uploads are committed atomically by the service, so readers
                // never see a partial blob. We still verify the bytes and remove the blob
                // if they do not match what the agent declared.
                var blobClient = GetBlobContainer().GetBlobClient(blobKey);
                await blobClient.UploadAsync(hashing, overwrite: true, ct);
                try
                {
                    var stored = Verify(blobKey, hashing, expectedSha256, expectedBytes);
                    logger.LogDebug("Stored blob {Key} → Azure ({Bytes} bytes)", blobKey, stored.Bytes);
                    return stored;
                }
                catch (BlobIntegrityException)
                {
                    await blobClient.DeleteIfExistsAsync(cancellationToken: CancellationToken.None);
                    throw;
                }
            }

            case "s3":
                throw new NotImplementedException("S3 upload not yet implemented.");

            default:
                throw new InvalidOperationException($"Unknown STORAGE_BACKEND: {_backend}");
        }
    }

    private static StoredBlob Verify(string blobKey, HashingReadStream hashing,
        string? expectedSha256, long? expectedBytes)
    {
        var actual = hashing.GetHashHex();
        if (expectedBytes is > 0 && hashing.BytesRead != expectedBytes)
            throw new BlobIntegrityException(
                $"Size mismatch for {blobKey}: received {hashing.BytesRead} bytes, expected {expectedBytes}");
        if (!string.IsNullOrEmpty(expectedSha256) &&
            !string.Equals(actual, expectedSha256, StringComparison.OrdinalIgnoreCase))
            throw new BlobIntegrityException(
                $"SHA-256 mismatch for {blobKey}: received {actual}, expected {expectedSha256}");
        return new StoredBlob(actual, hashing.BytesRead);
    }

    /// <summary>
    /// Filesystem path for a blob that lives on local disk: either under
    /// LOCAL_STORAGE_PATH, or — for <c>volume://</c> keys written by the bulk
    /// importer — inside a registered read-only storage volume.
    /// </summary>
    private string ResolveLocalPath(string blobKey) =>
        StorageVolumeRegistry.IsVolumeKey(blobKey)
            ? volumes.ResolvePath(blobKey)
            : Path.Combine(_localBase, blobKey.Replace('/', Path.DirectorySeparatorChar));

    /// <summary>Volume keys are always local files, whatever the primary backend is.</summary>
    private bool IsLocal(string blobKey) =>
        StorageVolumeRegistry.IsVolumeKey(blobKey) || _backend.Equals("local", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Generates a time-limited read URL for a blob (SAS for Azure, pre-signed for S3).
    /// Local storage falls back to the server-proxied endpoint.
    /// </summary>
    public (string Url, DateTime ExpiresAt) GenerateReadUrl(string blobKey, string instanceUid)
    {
        switch (_backend.ToLower())
        {
            case "azure":
                return GenerateAzureReadUrl(blobKey);
            case "s3":
                throw new NotImplementedException(
                    "S3 pre-signed read URLs: add AWSSDK.S3 and implement GenerateS3ReadUrl.");
            case "local":
                // Local storage: return server-proxied URL
                var expiry = DateTime.UtcNow.AddMinutes(30);
                return ($"/api/instances/{instanceUid}/file", expiry);
            default:
                throw new InvalidOperationException($"Unknown STORAGE_BACKEND: {_backend}");
        }
    }

    private (string Url, DateTime ExpiresAt) GenerateAzureReadUrl(string blobKey)
    {
        var container = GetBlobContainer();
        var blobClient = container.GetBlobClient(blobKey);

        var expiry = DateTimeOffset.UtcNow.AddMinutes(30);
        var sasBuilder = new Azure.Storage.Sas.BlobSasBuilder
        {
            BlobContainerName = container.Name,
            BlobName          = blobKey,
            Resource          = "b",
            ExpiresOn         = expiry,
        };
        sasBuilder.SetPermissions(Azure.Storage.Sas.BlobSasPermissions.Read);

        var sasUri = blobClient.GenerateSasUri(sasBuilder);
        return (sasUri.ToString(), expiry.UtcDateTime);
    }

    /// <summary>
    /// Returns the permanent retrieval URI for a stored blob.
    /// Local: absolute file path; Azure: blob URL; S3: S3 URI.
    /// </summary>
    public string GetBlobUri(string blobKey)
    {
        if (StorageVolumeRegistry.IsVolumeKey(blobKey))
            return ResolveLocalPath(blobKey);

        switch (_backend.ToLower())
        {
            case "local":
                return Path.GetFullPath(ResolveLocalPath(blobKey));
            case "azure":
                var container = GetBlobContainer();
                return container.GetBlobClient(blobKey).Uri.ToString();
            case "s3":
                var bucket = config["S3_BUCKET"] ?? "dicom-files";
                var region = config["AWS_REGION"] ?? "us-east-1";
                return $"s3://{bucket}/{blobKey}";
            default:
                return blobKey;
        }
    }

    // ── Streaming reads (no temp copies, no buffering) ────────────────────────

    /// <summary>
    /// For the local backend, the absolute path of the stored blob (or null if it does
    /// not exist). Lets callers read straight from the NAS / filesystem without copying.
    /// Always null for remote backends.
    /// </summary>
    public string? TryGetLocalPath(string blobKey)
    {
        if (!IsLocal(blobKey)) return null;
        var path = Path.GetFullPath(ResolveLocalPath(blobKey));
        return File.Exists(path) ? path : null;
    }

    /// <summary>
    /// Opens the blob for sequential reading. Caller disposes the stream.
    /// Throws <see cref="FileNotFoundException"/> if the blob is missing.
    /// </summary>
    public async Task<(Stream Stream, long? Length)> OpenReadAsync(string blobKey, CancellationToken ct = default)
    {
        switch (IsLocal(blobKey) ? "local" : _backend.ToLower())
        {
            case "local":
            {
                var path = ResolveLocalPath(blobKey);
                if (!File.Exists(path))
                    throw new FileNotFoundException($"Blob not found: {path}");
                // FileShare.Delete: an atomic re-ingest (rename over this path) never blocks on readers.
                var fs = new FileStream(path, FileMode.Open, FileAccess.Read,
                    FileShare.Read | FileShare.Delete, 1 << 16,
                    FileOptions.Asynchronous | FileOptions.SequentialScan);
                return (fs, fs.Length);
            }
            case "azure":
            {
                var blob = GetBlobContainer().GetBlobClient(blobKey);
                try
                {
                    var props = await blob.GetPropertiesAsync(cancellationToken: ct);
                    var stream = await blob.OpenReadAsync(cancellationToken: ct);
                    return (stream, props.Value.ContentLength);
                }
                catch (Azure.RequestFailedException ex) when (ex.Status == 404)
                {
                    throw new FileNotFoundException($"Azure blob not found: {blobKey}", ex);
                }
            }
            case "s3":
                throw new NotImplementedException("S3 storage: not yet implemented.");
            default:
                throw new InvalidOperationException($"Unknown STORAGE_BACKEND: {_backend}");
        }
    }

    /// <summary>
    /// A file on local disk holding the blob, for libraries that need a path (fo-dicom).
    /// Local backend: the stored file itself, no copy. Remote backends: a temp download
    /// that is deleted when the handle is disposed.
    /// </summary>
    public async Task<LocalBlobFile> GetLocalFileAsync(string blobKey)
    {
        var direct = TryGetLocalPath(blobKey);
        if (direct is not null)
            return new LocalBlobFile(direct, isTemporary: false);
        if (IsLocal(blobKey))
            throw new FileNotFoundException($"Blob not found: {ResolveLocalPath(blobKey)}");
        return new LocalBlobFile(await FetchToTempAsync(blobKey), isTemporary: true);
    }

    public async Task<string> FetchToTempAsync(string blobKey)
    {
        var tmp = Path.Combine(Path.GetTempPath(), $"dcm_{Guid.NewGuid():N}.dcm");

        switch (IsLocal(blobKey) ? "local" : _backend.ToLower())
        {
            case "local":
                await FetchLocalAsync(blobKey, tmp);
                break;
            case "s3":
                await FetchS3Async(blobKey, tmp);
                break;
            case "azure":
                await FetchAzureAsync(blobKey, tmp);
                break;
            default:
                throw new InvalidOperationException($"Unknown STORAGE_BACKEND: {_backend}");
        }

        logger.LogDebug("Fetched blob {Key} → {Tmp}", blobKey, tmp);
        return tmp;
    }

    private Task FetchLocalAsync(string blobKey, string dest)
    {
        var src = ResolveLocalPath(blobKey);
        if (!File.Exists(src))
            throw new FileNotFoundException($"Blob not found: {src}");
        File.Copy(src, dest, overwrite: true);
        return Task.CompletedTask;
    }

    private Task FetchS3Async(string blobKey, string dest)
    {
        // S3 support requires adding AWSSDK.S3 package and uncommenting this implementation.
        // See INSTALL.md § Cloud Storage for setup instructions.
        throw new NotImplementedException(
            "S3 storage: add PackageReference for AWSSDK.S3 to DicomArchive.Server.csproj " +
            "then implement FetchS3Async using AmazonS3Client.");
    }

    private async Task FetchAzureAsync(string blobKey, string dest)
    {
        var container = GetBlobContainer();
        var blobClient = container.GetBlobClient(blobKey);

        if (!await blobClient.ExistsAsync())
            throw new FileNotFoundException($"Azure blob not found: {blobKey}");

        await using var stream = File.OpenWrite(dest);
        await blobClient.DownloadToAsync(stream);
    }

    private BlobContainerClient GetBlobContainer()
    {
        if (_blobContainer is not null)
            return _blobContainer;

        // Aspire injects "ConnectionStrings:blobs"; fall back to env var
        var connectionString = config.GetConnectionString("blobs")
            ?? config["AZURE_STORAGE_CONNECTION_STRING"]
            ?? throw new InvalidOperationException(
                "Azure storage requires ConnectionStrings:blobs or AZURE_STORAGE_CONNECTION_STRING");

        // Strip ";ContainerName=..." appended by Aspire blob resource references
        connectionString = string.Join(';',
            connectionString.Split(';')
                .Where(p => !p.StartsWith("ContainerName=", StringComparison.OrdinalIgnoreCase)));

        var serviceClient = new BlobServiceClient(connectionString);
        _blobContainer = serviceClient.GetBlobContainerClient(_azureContainer);
        _blobContainer.CreateIfNotExists();
        return _blobContainer;
    }
}

/// <summary>Result of a verified blob write: the hash and length of the bytes actually stored.</summary>
public sealed record StoredBlob(string Sha256, long Bytes);

/// <summary>Thrown when received bytes do not match the declared size or SHA-256.</summary>
public sealed class BlobIntegrityException(string message) : Exception(message);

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
