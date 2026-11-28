using MindStudio.Engine;
using NAudio.MediaFoundation;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace MindStudio.App;

/// <summary>Reading music files into memory and writing finished renders back out.</summary>
internal static class AudioIO
{
    public const string OpenFilter = "Audio files|*.mp3;*.wav;*.flac;*.m4a;*.aac;*.wma;*.aif;*.aiff|All files|*.*";

    /// <summary>Decodes any format Windows can read into a stereo float buffer (mono is copied to both ears).</summary>
    public static StereoBuffer Load(string path)
    {
        using var reader = new AudioFileReader(path);
        int channels = reader.WaveFormat.Channels;
        int sampleRate = reader.WaveFormat.SampleRate;

        // AudioFileReader.Length is the decoded float stream's size in bytes; use it as a first guess.
        int guess = (int)Math.Clamp(reader.Length / 4 / channels, sampleRate, int.MaxValue / 4);
        var left = new float[guess];
        var right = new float[guess];
        int frames = 0;

        var chunk = new float[sampleRate * channels];
        int read;
        while ((read = reader.Read(chunk, 0, chunk.Length)) > 0)
        {
            int got = read / channels;
            if (frames + got > left.Length)
            {
                int newSize = Math.Max(left.Length * 2, frames + got);
                Array.Resize(ref left, newSize);
                Array.Resize(ref right, newSize);
            }
            for (int f = 0; f < got; f++)
            {
                int i = f * channels;
                left[frames + f] = chunk[i];
                right[frames + f] = channels > 1 ? chunk[i + 1] : chunk[i];
            }
            frames += got;
        }

        Array.Resize(ref left, frames);
        Array.Resize(ref right, frames);
        return new StereoBuffer(left, right, sampleRate);
    }

    public static void SaveWav(StereoBuffer audio, string path)
    {
        var provider = new BufferSampleProvider(audio);
        WaveFileWriter.CreateWaveFile16(path, provider);
    }

    /// <summary>320 kbps constant bit rate, using the MP3 encoder built into Windows 8 and later.</summary>
    public static void SaveMp3(StereoBuffer audio, string path)
    {
        var provider = new BufferSampleProvider(audio);
        MediaFoundationEncoder.EncodeToMp3(new SampleToWaveProvider16(provider), path, 320000);
    }
}

/// <summary>
/// Plays a <see cref="StereoBuffer"/>. The buffer can be swapped while playing (after a re-render)
/// without losing the position, and <see cref="Bypass"/> flips to the original music for A/B comparison.
/// </summary>
internal sealed class BufferSampleProvider : ISampleProvider
{
    private readonly object _lock = new();
    private StereoBuffer _processed;
    private StereoBuffer? _original;
    private long _position; // in frames

    public WaveFormat WaveFormat { get; }
    public bool Bypass { get; set; }

    public BufferSampleProvider(StereoBuffer processed, StereoBuffer? original = null)
    {
        _processed = processed;
        _original = original;
        WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(processed.SampleRate, 2);
    }

    public void Swap(StereoBuffer processed, StereoBuffer? original)
    {
        lock (_lock) { _processed = processed; _original = original; }
    }

    public long PositionFrames
    {
        get { lock (_lock) return _position; }
        set { lock (_lock) _position = Math.Clamp(value, 0, _processed.Length); }
    }

    public int LengthFrames { get { lock (_lock) return _processed.Length; } }

    public int Read(float[] buffer, int offset, int count)
    {
        lock (_lock)
        {
            var src = Bypass && _original != null && _original.Length == _processed.Length ? _original : _processed;
            int frames = (int)Math.Min(count / 2, src.Length - _position);
            if (frames <= 0) return 0;
            int p = (int)_position;
            for (int f = 0; f < frames; f++)
            {
                buffer[offset + 2 * f] = src.Left[p + f];
                buffer[offset + 2 * f + 1] = src.Right[p + f];
            }
            _position += frames;
            return frames * 2;
        }
    }
}
