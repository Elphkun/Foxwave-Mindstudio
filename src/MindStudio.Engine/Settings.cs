namespace MindStudio.Engine;

/// <summary>A way of pulsing the music itself at the beat rate.</summary>
public sealed class MusicEffect
{
    public bool Enabled { get; set; }

    /// <summary>0..1. How strongly the effect pulses. 0 = no change, 1 = full effect.</summary>
    public double Depth { get; set; } = 0.5;

    /// <summary>0..1. Pulse shape: 0 = smooth sine wave, 1 = sharp on/off (square-like).</summary>
    public double Sharpness { get; set; } = 0.2;
}

/// <summary>Which part of the music's frequency range the entrainment pulses act on.</summary>
public sealed class BandLimit
{
    public bool Enabled { get; set; } = true;
    public double LowHz { get; set; } = 200.0;
    public double HighHz { get; set; } = 700.0;

    /// <summary>true = 24 dB/octave edges (tighter band), false = 12 dB/octave (softer edges).</summary>
    public bool Steep { get; set; } = true;
}

public enum ToneKind
{
    /// <summary>Slightly different pitch in each ear. Needs headphones.</summary>
    Binaural,
    /// <summary>Two close pitches mixed together, so the beat is in the sound itself. No headphones needed.</summary>
    Monaural,
    /// <summary>One pitch switched on and off at the beat rate. No headphones needed.</summary>
    Isochronic,
}

/// <summary>An optional pure-tone layer that follows the same beat program as the music.</summary>
public sealed class ToneLayer
{
    public bool Enabled { get; set; }
    public ToneKind Kind { get; set; } = ToneKind.Binaural;

    /// <summary>The pitch you hear (carrier), in Hz. 100..400 Hz is typical and blends well under music.</summary>
    public double PitchHz { get; set; } = 200.0;

    /// <summary>Tone loudness in dB below full scale. -30 sits quietly under most music.</summary>
    public double VolumeDb { get; set; } = -30.0;

    /// <summary>Isochronic only: 0 = smooth pulse, 1 = hard on/off.</summary>
    public double Sharpness { get; set; } = 0.6;
}

public sealed class EntrainmentSettings
{
    /// <summary>Pulses the music's loudness (amplitude modulation). The classic, strongest method.
    /// Mind WorkStation called this "Amplitude Entrainment" and used it by default.</summary>
    public MusicEffect VolumePulse { get; set; } = new() { Enabled = true, Depth = 0.7, Sharpness = 0.2 };

    /// <summary>
    /// Mind WorkStation's "frequency band selector": the volume and left-right pulses act only on this band
    /// of the music and leave everything else untouched. Much subtler than pulsing the whole mix.
    /// The MWS manual recommends 200..700 Hz for nearly any music.
    /// </summary>
    public BandLimit Band { get; set; } = new();

    /// <summary>
    /// Pitch panning: the pitch rises slightly in one ear while it falls in the other, swapping each beat.
    /// Gives a binaural-style beat from the music itself. Headphones needed. MWS defaulted to 50% for music.
    /// </summary>
    public MusicEffect PitchPan { get; set; } = new() { Enabled = false, Depth = 0.5, Sharpness = 0.0 };

    /// <summary>Opens and closes a low-pass filter at the beat rate, so the brightness pulses. Gentler on music.</summary>
    public MusicEffect FilterPulse { get; set; } = new() { Enabled = false, Depth = 0.6, Sharpness = 0.1 };

    /// <summary>Pulses left and right ears in turn (opposite phase). Best with headphones.</summary>
    public MusicEffect StereoPulse { get; set; } = new() { Enabled = false, Depth = 0.4, Sharpness = 0.2 };

    /// <summary>Filter sweep range for <see cref="FilterPulse"/>.</summary>
    public double FilterLowHz { get; set; } = 500.0;
    public double FilterHighHz { get; set; } = 12000.0;

    public List<ToneLayer> Tones { get; set; } = new()
    {
        new ToneLayer { Enabled = false, Kind = ToneKind.Binaural, PitchHz = 200, VolumeDb = -30 },
        new ToneLayer { Enabled = false, Kind = ToneKind.Isochronic, PitchHz = 300, VolumeDb = -34, Sharpness = 0.6 },
    };

    /// <summary>Music level in dB (0 = unchanged).</summary>
    public double MusicGainDb { get; set; } = 0.0;

    /// <summary>The effects grow from nothing to full strength over this many seconds, so the start isn't jarring.</summary>
    public double EaseInSec { get; set; } = 30.0;

    /// <summary>The effects fade back out over the last this-many seconds.</summary>
    public double EaseOutSec { get; set; } = 10.0;

    /// <summary>Scale the finished mix down if it would clip.</summary>
    public bool PreventClipping { get; set; } = true;

    /// <summary>A deep copy, so a render in the background never sees half-edited values.</summary>
    public EntrainmentSettings Clone() =>
        System.Text.Json.JsonSerializer.Deserialize<EntrainmentSettings>(System.Text.Json.JsonSerializer.Serialize(this))!;
}
