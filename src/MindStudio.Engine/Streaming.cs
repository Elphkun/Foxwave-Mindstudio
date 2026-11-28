namespace MindStudio.Engine;

/// <summary>
/// Stereo audio that can be read a block at a time and repositioned. A decoded file, a playlist or silence:
/// the entrainment stream doesn't care, and never needs the whole thing in memory.
/// </summary>
public interface IStereoSource
{
    int SampleRate { get; }

    /// <summary>Total length in frames (one frame = one left and one right sample).</summary>
    long LengthFrames { get; }

    /// <summary>Current read position in frames. Setting it seeks.</summary>
    long Position { get; set; }

    /// <summary>Reads up to <paramref name="count"/> frames into the two arrays. Returns 0 at the end.</summary>
    int Read(float[] left, float[] right, int count);
}

/// <summary>Reads from a <see cref="StereoBuffer"/> already in memory (tests, short clips).</summary>
public sealed class BufferSource : IStereoSource
{
    private readonly StereoBuffer _buf;
    private long _pos;
    public BufferSource(StereoBuffer buf) { _buf = buf; }
    public int SampleRate => _buf.SampleRate;
    public long LengthFrames => _buf.Length;
    public long Position { get => _pos; set => _pos = Math.Clamp(value, 0, _buf.Length); }

    public int Read(float[] left, float[] right, int count)
    {
        int n = (int)Math.Min(count, _buf.Length - _pos);
        if (n <= 0) return 0;
        Array.Copy(_buf.Left, _pos, left, 0, n);
        Array.Copy(_buf.Right, _pos, right, 0, n);
        _pos += n;
        return n;
    }
}

/// <summary>Silence of a set length, for tones-only sessions. Uses no memory however long it is.</summary>
public sealed class SilenceSource : IStereoSource
{
    private long _pos;
    public SilenceSource(double seconds, int sampleRate)
    {
        SampleRate = sampleRate;
        LengthFrames = Math.Max(1, (long)Math.Round(seconds * sampleRate));
    }
    public int SampleRate { get; }
    public long LengthFrames { get; }
    public long Position { get => _pos; set => _pos = Math.Clamp(value, 0, LengthFrames); }

    public int Read(float[] left, float[] right, int count)
    {
        int n = (int)Math.Min(count, LengthFrames - _pos);
        if (n <= 0) return 0;
        Array.Clear(left, 0, n);
        Array.Clear(right, 0, n);
        _pos += n;
        return n;
    }
}

