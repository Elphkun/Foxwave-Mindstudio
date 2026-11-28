namespace MindStudio.Engine;

/// <summary>One point on the beat-rate timeline: at <see cref="TimeSec"/> the beat is <see cref="Hz"/>.</summary>
public sealed class BeatNode
{
    public double TimeSec { get; set; }
    public double Hz { get; set; }

    public BeatNode() { }
    public BeatNode(double timeSec, double hz) { TimeSec = timeSec; Hz = hz; }
}

/// <summary>
/// The "session plan": how fast the entrainment pulses at every moment.
/// Values glide in a straight line between nodes and hold flat before the first and after the last.
/// </summary>
public sealed class BeatProgram
{
    public const double MinHz = 0.5;
    public const double MaxHz = 40.0;

    public List<BeatNode> Nodes { get; set; } = new();

    public void Sort() => Nodes.Sort((a, b) => a.TimeSec.CompareTo(b.TimeSec));

    public double HzAt(double t)
    {
        if (Nodes.Count == 0) return 10.0;
        if (t <= Nodes[0].TimeSec) return Nodes[0].Hz;
        for (int i = 1; i < Nodes.Count; i++)
        {
            var b = Nodes[i];
            if (t <= b.TimeSec)
            {
                var a = Nodes[i - 1];
                double span = b.TimeSec - a.TimeSec;
                if (span <= 0) return b.Hz;
                return a.Hz + (b.Hz - a.Hz) * (t - a.TimeSec) / span;
            }
        }
        return Nodes[^1].Hz;
    }

    public BeatProgram Clone() => new() { Nodes = Nodes.Select(n => new BeatNode(n.TimeSec, n.Hz)).ToList() };

    /// <summary>Stretches node times so the last node lands at <paramref name="newLengthSec"/>.</summary>
    public void Rescale(double oldLengthSec, double newLengthSec)
    {
        if (oldLengthSec <= 0) return;
        double k = newLengthSec / oldLengthSec;
        foreach (var n in Nodes) n.TimeSec *= k;
    }

    /// <summary>Common name for a beat rate, for display only. Boundaries vary between sources.</summary>
    public static string BandName(double hz) => hz switch
    {
        < 4 => "Delta",
        < 8 => "Theta",
        < 12 => "Alpha",
        < 15 => "SMR",
        < 30 => "Beta",
        _ => "Gamma",
    };
}
