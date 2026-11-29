using DicomArchive.Server.Services;

namespace DicomArchive.Server.Endpoints;

/// <summary>
/// HTTP responses for stored DICOM blobs. Nothing is buffered in memory or copied to
/// temp files, so multi-gigabyte DBT objects cost a fixed amount of server memory.
/// </summary>
public static class DicomBlobResults
{
    /// <summary>
    /// application/dicom download of one blob.
    /// Local Part 10 file  → served by the host directly (sendfile, HTTP Range supported).
    /// Legacy / remote blob → streamed, with the Part 10 preamble added if missing.
    /// </summary>
    public static async Task<IResult> FileAsync(
        StorageService storage, ILogger logger, string blobKey, string fileName, CancellationToken ct)
    {
        try
        {
            var local = storage.TryGetLocalPath(blobKey);
            if (local is not null && await DicomPart10.FileHasPrefixAsync(local, ct))
                return Results.File(local, "application/dicom", fileName, enableRangeProcessing: true);

            var (raw, length) = await storage.OpenReadAsync(blobKey, ct);
            var (stream, _) = await DicomPart10.NormaliseAsync(raw, length, ct);
            return Results.Stream(stream, "application/dicom", fileName);
        }
        catch (FileNotFoundException ex)
        {
            return BlobMissing(logger, blobKey, ex);
        }
    }

    /// <summary>
    /// WADO-RS multipart/related response containing one instance, streamed with a
    /// known Content-Length when the blob size is known.
    /// </summary>
    public static async Task<IResult> MultipartAsync(
        HttpContext ctx, StorageService storage, ILogger logger, string blobKey, CancellationToken ct)
    {
        Stream stream;
        long? length;
        try
        {
            var (raw, rawLength) = await storage.OpenReadAsync(blobKey, ct);
            (stream, length) = await DicomPart10.NormaliseAsync(raw, rawLength, ct);
        }
        catch (FileNotFoundException ex)
        {
            return BlobMissing(logger, blobKey, ex);
        }

        const string boundary = "DICOMwebBoundary";
        var head = System.Text.Encoding.ASCII.GetBytes(
            $"--{boundary}\r\nContent-Type: application/dicom\r\n\r\n");
        var tail = System.Text.Encoding.ASCII.GetBytes($"\r\n--{boundary}--\r\n");

        if (length is { } len)
            ctx.Response.ContentLength = head.Length + len + tail.Length;

        return Results.Stream(async body =>
        {
            await using (stream)
            {
                await body.WriteAsync(head, ct);
                await stream.CopyToAsync(body, 1 << 16, ct);
                await body.WriteAsync(tail, ct);
            }
        }, $"multipart/related; type=\"application/dicom\"; boundary={boundary}");
    }

    private static IResult BlobMissing(ILogger logger, string blobKey, Exception ex)
    {
        // Metadata says the instance exists but the bytes are gone: an integrity problem
        // worth an operator's attention, not a routine 404.
        logger.LogError("Indexed blob is missing from storage: {BlobKey} ({Error})", blobKey, ex.Message);
        return Results.Problem($"Stored file for this instance is missing ({blobKey})", statusCode: 404);
    }
}
