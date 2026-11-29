namespace DicomArchive.Server.Services;

/// <summary>
/// Serves stored blobs as conformant DICOM Part 10 files.
///
/// Blobs archived by agents before v2.1 were written without the 128-byte preamble
/// and "DICM" prefix (they start directly with the group 0002 File Meta elements).
/// fo-dicom reads those, but DICOMweb clients such as OHIF / dicomParser require the
/// prefix. Rather than rewriting the archive, the prefix is added on the fly when a
/// blob is streamed to an HTTP client.
/// </summary>
public static class DicomPart10
{
    public const int PrefixLength = 132; // 128-byte preamble + "DICM"

    private static readonly byte[] Prefix = CreatePrefix();

    private static byte[] CreatePrefix()
    {
        var p = new byte[PrefixLength];
        "DICM"u8.CopyTo(p.AsSpan(128));
        return p;
    }

    /// <summary>True if the first 132 bytes are a preamble followed by "DICM".</summary>
    public static bool HasPrefix(ReadOnlySpan<byte> head) =>
        head.Length >= PrefixLength && head.Slice(128, 4).SequenceEqual("DICM"u8);

    /// <summary>A preamble-less blob that starts with File Meta group 0002 (little endian).</summary>
    private static bool StartsWithFileMeta(ReadOnlySpan<byte> head) =>
        head.Length >= 2 && head[0] == 0x02 && head[1] == 0x00;

    public static async Task<bool> FileHasPrefixAsync(string path, CancellationToken ct = default)
    {
        await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 4096, FileOptions.Asynchronous);
        var head = new byte[PrefixLength];
        var n = await fs.ReadAtLeastAsync(head, PrefixLength, throwOnEndOfStream: false, ct);
        return HasPrefix(head.AsSpan(0, n));
    }

    /// <summary>
    /// Wraps <paramref name="source"/> so it yields a Part 10 file, adding the preamble
    /// and prefix if the blob lacks them. Takes ownership of <paramref name="source"/>.
    /// </summary>
    public static async Task<(Stream Stream, long? Length)> NormaliseAsync(
        Stream source, long? length, CancellationToken ct = default)
    {
        var head = new byte[PrefixLength];
        var n = await source.ReadAtLeastAsync(head, PrefixLength, throwOnEndOfStream: false, ct);
        var span = head.AsSpan(0, n);

        if (!HasPrefix(span) && StartsWithFileMeta(span))
        {
            var prefixed = new byte[PrefixLength + n];
            Prefix.CopyTo(prefixed, 0);
            span.CopyTo(prefixed.AsSpan(PrefixLength));
            return (new PrefixedReadStream(prefixed, source), length + PrefixLength);
        }
        return (new PrefixedReadStream(span.ToArray(), source), length);
    }
}

/// <summary>Read-only stream: a small in-memory prefix followed by the rest of an inner stream.</summary>
internal sealed class PrefixedReadStream(byte[] prefix, Stream inner) : Stream
{
    private int _prefixPos;

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
    {
        if (_prefixPos < prefix.Length)
        {
            var n = Math.Min(buffer.Length, prefix.Length - _prefixPos);
            prefix.AsMemory(_prefixPos, n).CopyTo(buffer);
            _prefixPos += n;
            return n;
        }
        return await inner.ReadAsync(buffer, ct);
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct)
        => ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();

    public override int Read(byte[] buffer, int offset, int count)
    {
        if (_prefixPos < prefix.Length)
        {
            var n = Math.Min(count, prefix.Length - _prefixPos);
            Array.Copy(prefix, _prefixPos, buffer, offset, n);
            _prefixPos += n;
            return n;
        }
        return inner.Read(buffer, offset, count);
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing) inner.Dispose();
        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        await inner.DisposeAsync();
        await base.DisposeAsync();
    }
}
