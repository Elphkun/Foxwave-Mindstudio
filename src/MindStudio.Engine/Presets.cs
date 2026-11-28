namespace MindStudio.Engine;

/// <summary>
/// Starter beat programs. Node times are fractions of the session length (0..1),
/// so a preset fits a 4-minute song or a 60-minute ambient track equally well.
/// The frequencies follow common brainwave-entrainment practice; they are starting points, not prescriptions.
/// </summary>
public sealed record Preset(string Name, string Description, (double Fraction, double Hz)[] Shape)
{
    public BeatProgram ToProgram(double lengthSec) => new()
    {
        Nodes = Shape.Select(p => new BeatNode(p.Fraction * lengthSec, p.Hz)).ToList(),
    };

    public override string ToString() => Name;
}

public static class Presets
{
    public static readonly Preset[] Builtin =
    {
        new("Relax (alpha)", "Settles from a waking 12 Hz into a calm 10 Hz alpha and stays there.",
            new[] { (0.0, 12.0), (0.2, 10.0), (1.0, 9.5) }),

        new("Meditate (theta)", "Alpha first, then a slow glide into 6 Hz theta for deep meditation.",
            new[] { (0.0, 12.0), (0.15, 10.0), (0.45, 6.5), (1.0, 6.0) }),

        new("Sleep (delta)", "Walks down through alpha and theta to 2 Hz delta.",
            new[] { (0.0, 10.0), (0.3, 6.0), (0.6, 3.0), (1.0, 2.0) }),

        new("Focus (SMR)", "Lifts to a steady 14 Hz, often used for calm concentration.",
            new[] { (0.0, 10.0), (0.15, 14.0), (1.0, 14.0) }),

        new("Energize (beta)", "Climbs to 18 Hz beta for alertness.",
            new[] { (0.0, 10.0), (0.25, 18.0), (1.0, 18.0) }),

        new("Wake up (theta to beta)", "Starts drowsy and finishes alert, for after a nap.",
            new[] { (0.0, 6.0), (0.5, 10.0), (1.0, 16.0) }),

        new("Steady 10 Hz", "One constant rate, handy for testing how each effect sounds.",
            new[] { (0.0, 10.0), (1.0, 10.0) }),
    };

    // Declared after Builtin on purpose: static fields initialise in order.
    /// <summary>The built-in presets. Presets read from a local folder of .mws sessions are added by the app at startup.</summary>
    public static readonly Preset[] All = Builtin;
}
