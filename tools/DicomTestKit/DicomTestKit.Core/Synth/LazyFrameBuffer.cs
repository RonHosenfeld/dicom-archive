using FellowOakDicom.IO.Buffer;

namespace DicomTestKit.Synth;

/// <summary>
/// Pixel data whose frames are generated on demand. fo-dicom streams large (non-memory) buffers via
/// GetByteRange/CopyToStream, so a 60-frame DBT object is never fully resident: only the most recently
/// generated frame is cached. Frame generation must be deterministic (it may run more than once).
/// </summary>
public sealed class LazyFrameBuffer : IByteBuffer
{
    private readonly Func<int, byte[]> _frame;
    private readonly int _frameSize;
    private readonly int _frames;
    private readonly object _gate = new();
    private int _cachedIndex = -1;
    private byte[]? _cached;

    public LazyFrameBuffer(int frames, int frameSize, Func<int, byte[]> frame)
    {
        _frames = frames; _frameSize = frameSize; _frame = frame;
    }

    public bool IsMemory => false;
    public long Size => (long)_frames * _frameSize + ((long)_frames * _frameSize & 1); // even length

    private byte[] Frame(int i)
    {
        lock (_gate)
        {
            if (i != _cachedIndex || _cached is null)
            {
                var f = _frame(i);
                if (f.Length != _frameSize)
                    throw new InvalidOperationException($"Frame {i} is {f.Length} bytes, expected {_frameSize}");
                _cached = f; _cachedIndex = i;
            }
            return _cached;
        }
    }

    public byte[] Data
    {
        get
        {
            var all = new byte[Size];
            for (int i = 0; i < _frames; i++)
                Buffer.BlockCopy(Frame(i), 0, all, i * _frameSize, _frameSize);
            return all;
        }
    }

    public void GetByteRange(long offset, int count, byte[] output)
    {
        long end = offset + count;
        int written = 0;
        while (offset < end)
        {
            int fi = (int)(offset / _frameSize);
            if (fi >= _frames) { Array.Clear(output, written, (int)(end - offset)); return; } // pad byte
            int within = (int)(offset % _frameSize);
            int n = (int)Math.Min(_frameSize - within, end - offset);
            Buffer.BlockCopy(Frame(fi), within, output, written, n);
            written += n; offset += n;
        }
    }

    public void CopyToStream(Stream s)
    {
        for (int i = 0; i < _frames; i++) s.Write(Frame(i), 0, _frameSize);
        if ((Size & 1) == 1) s.WriteByte(0);
    }

    public async Task CopyToStreamAsync(Stream s, CancellationToken cancellationToken)
    {
        for (int i = 0; i < _frames; i++)
            await s.WriteAsync(Frame(i).AsMemory(0, _frameSize), cancellationToken).ConfigureAwait(false);
        if ((Size & 1) == 1) s.WriteByte(0);
    }

    public static byte[] ToBytes(ushort[] px)
    {
        var b = new byte[px.Length * 2];
        Buffer.BlockCopy(px, 0, b, 0, b.Length);
        return b;
    }
}
