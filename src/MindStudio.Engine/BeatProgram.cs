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

    /// <summary>
    /// How many beat cycles have gone by from 0 to <paramref name="t"/> seconds, with the rate clamped to
    /// MinHz..MaxHz as the renderer does. Lets playback jump anywhere and stay exactly in step with the beat.
    /// </summary>
    public double CyclesUntil(double t)
    {
        if (t <= 0) return 0;
        if (Nodes.Count == 0) return 10.0 * t;

        // Same shape as HzAt: flat before the first point, straight lines between points, flat after the last.
        double sum = 0, prevT = 0, prevHz = Nodes[0].Hz;
        foreach (var n in Nodes)
        {
            double nt = Math.Max(n.TimeSec, prevT);
            if (nt > prevT)
            {
                double end = Math.Min(nt, t);
                double hzEnd = prevHz + (n.Hz - prevHz) * (end - prevT) / (nt - prevT);
                sum += ClampedLineIntegral(prevHz, hzEnd, end - prevT);
                if (t <= nt) return sum;
            }
            prevT = nt; prevHz = n.Hz;
        }
        return sum + ClampedLineIntegral(prevHz, prevHz, t - prevT);
    }

    /// <summary>Exact integral over dt seconds of a line from a to b, clamped to MinHz..MaxHz.</summary>
    private static double ClampedLineIntegral(double a, double b, double dt)
    {
        if (dt <= 0) return 0;
        // Split where the line crosses the limits; each piece is then flat or straight.
        var cuts = new List<double> { 0, 1 };
        if (b != a)
            foreach (double lim in new[] { MinHz, MaxHz })
            {
                double u = (lim - a) / (b - a);
                if (u > 0 && u < 1) cuts.Add(u);
            }
        cuts.Sort();
        double sum = 0;
        for (int i = 1; i < cuts.Count; i++)
        {
            double u0 = cuts[i - 1], u1 = cuts[i];
            double v0 = Math.Clamp(a + (b - a) * u0, MinHz, MaxHz), v1 = Math.Clamp(a + (b - a) * u1, MinHz, MaxHz);
            sum += 0.5 * (v0 + v1) * (u1 - u0);
        }
        return sum * dt;
    }

    /// <summary>
    /// The same program up to <paramref name="t"/>, then holding the rate it had at that moment for good: the points
    /// after <paramref name="t"/> are dropped. The beat lines up exactly with the original up to that moment.
    /// </summary>
    public BeatProgram HoldFrom(double t)
    {
        var p = Clone();
        p.Sort();
        double hz = HzAt(t);
        p.Nodes.RemoveAll(n => n.TimeSec >= t);
        p.Nodes.Add(new BeatNode(Math.Max(0, t), hz));
        return p;
    }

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
