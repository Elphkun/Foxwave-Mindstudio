using System.Drawing.Drawing2D;
using MindStudio.Engine;

namespace MindStudio.App;

/// <summary>
/// The timeline graph: beat rate (Hz, log scale) against time.
/// Click empty space to add a point, drag a point to move it, right-click a point to delete it.
/// </summary>
internal sealed class BeatProgramEditor : Control
{
    private const int PadLeft = 52, PadRight = 16, PadTop = 12, PadBottom = 28;
    private const float NodeRadius = 6f;

    private BeatProgram _program = new();
    private double _lengthSec = 600;
    private double _playheadSec = -1;
    private BeatNode? _dragging;
    private BeatNode? _hover;

    public event EventHandler? ProgramChanged;

    public BeatProgramEditor()
    {
        DoubleBuffered = true;
        SetStyle(ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
        BackColor = Color.FromArgb(22, 24, 32);
        Font = new Font("Segoe UI", 8.5f);
        MinimumSize = new Size(300, 180);
    }

    public BeatProgram Program
    {
        get => _program;
        set { _program = value; _program.Sort(); Invalidate(); }
    }

    public double LengthSec
    {
        get => _lengthSec;
        set { _lengthSec = Math.Max(1, value); Invalidate(); }
    }

    /// <summary>Negative hides the playhead.</summary>
    public double PlayheadSec
    {
        get => _playheadSec;
        set { _playheadSec = value; Invalidate(); }
    }

    private RectangleF Plot => new(PadLeft, PadTop, Math.Max(10, Width - PadLeft - PadRight), Math.Max(10, Height - PadTop - PadBottom));

    private static readonly double LogMin = Math.Log(BeatProgram.MinHz), LogMax = Math.Log(BeatProgram.MaxHz);

    private float XOf(double t) { var p = Plot; return p.Left + (float)(t / _lengthSec) * p.Width; }
    private float YOf(double hz) { var p = Plot; return p.Bottom - (float)((Math.Log(hz) - LogMin) / (LogMax - LogMin)) * p.Height; }
    private double TimeAt(float x) { var p = Plot; return Math.Clamp((x - p.Left) / p.Width * _lengthSec, 0, _lengthSec); }
    private double HzAt(float y)
    {
        var p = Plot;
        double f = Math.Clamp((p.Bottom - y) / p.Height, 0, 1);
        return Math.Round(Math.Exp(LogMin + f * (LogMax - LogMin)), 2);
    }

    private static readonly (string Name, double Lo, double Hi, Color Tint)[] Bands =
    {
        ("Delta", 0.5, 4, Color.FromArgb(40, 70, 90, 170)),
        ("Theta", 4, 8, Color.FromArgb(40, 100, 80, 170)),
        ("Alpha", 8, 12, Color.FromArgb(40, 60, 150, 140)),
        ("SMR", 12, 15, Color.FromArgb(40, 120, 160, 80)),
        ("Beta", 15, 30, Color.FromArgb(40, 170, 140, 60)),
        ("Gamma", 30, 40, Color.FromArgb(40, 170, 90, 70)),
    };

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var plot = Plot;
        using var text = new SolidBrush(Color.FromArgb(170, 176, 196));
        using var grid = new Pen(Color.FromArgb(48, 52, 66));

        // Brainwave bands as tinted strips, labelled on the right.
        foreach (var b in Bands)
        {
            float y1 = YOf(b.Hi), y2 = YOf(b.Lo);
            using var brush = new SolidBrush(b.Tint);
            g.FillRectangle(brush, plot.Left, y1, plot.Width, y2 - y1);
            var size = g.MeasureString(b.Name, Font);
            if (y2 - y1 > size.Height)
                g.DrawString(b.Name, Font, text, plot.Right - size.Width - 4, (y1 + y2 - size.Height) / 2);
        }

        // Hz grid.
        foreach (double hz in new[] { 0.5, 1, 2, 4, 8, 12, 15, 20, 30, 40 })
        {
            float y = YOf(hz);
            g.DrawLine(grid, plot.Left, y, plot.Right, y);
            string label = hz < 1 ? "0.5 Hz" : $"{hz:0} Hz";
            var s = g.MeasureString(label, Font);
            g.DrawString(label, Font, text, plot.Left - s.Width - 4, y - s.Height / 2);
        }

        // Time grid: pick a step that gives roughly 6 to 12 labels.
        double[] steps = { 10, 30, 60, 120, 300, 600, 900, 1800 };
        double step = steps.FirstOrDefault(st => _lengthSec / st <= 12, 3600);
        for (double t = 0; t <= _lengthSec + 0.001; t += step)
        {
            float x = XOf(t);
            g.DrawLine(grid, x, plot.Top, x, plot.Bottom);
            string label = TimeSpan.FromSeconds(t).ToString(t >= 3600 ? @"h\:mm\:ss" : @"m\:ss");
            var s = g.MeasureString(label, Font);
            g.DrawString(label, Font, text, Math.Min(x - s.Width / 2, Width - s.Width), plot.Bottom + 6);
        }

        // The beat line, held flat before the first and after the last point.
        var nodes = _program.Nodes;
        if (nodes.Count > 0)
        {
            var pts = new List<PointF> { new(plot.Left, YOf(nodes[0].Hz)) };
            pts.AddRange(nodes.Select(n => new PointF(XOf(n.TimeSec), YOf(n.Hz))));
            pts.Add(new PointF(plot.Right, YOf(nodes[^1].Hz)));
            using var line = new Pen(Color.FromArgb(120, 200, 255), 2.2f);
            g.DrawLines(line, pts.ToArray());

            foreach (var n in nodes)
            {
                float x = XOf(n.TimeSec), y = YOf(n.Hz);
                bool hot = n == _hover || n == _dragging;
                using var fill = new SolidBrush(hot ? Color.White : Color.FromArgb(120, 200, 255));
                g.FillEllipse(fill, x - NodeRadius, y - NodeRadius, NodeRadius * 2, NodeRadius * 2);
                if (hot)
                {
                    string tip = $"{n.Hz:0.##} Hz {BeatProgram.BandName(n.Hz)} at {TimeSpan.FromSeconds(n.TimeSec):m\\:ss}";
                    var s = g.MeasureString(tip, Font);
                    float tx = Math.Clamp(x + 10, plot.Left, plot.Right - s.Width);
                    float ty = Math.Max(plot.Top, y - s.Height - 8);
                    using var bg = new SolidBrush(Color.FromArgb(220, 10, 12, 18));
                    g.FillRectangle(bg, tx - 3, ty - 1, s.Width + 6, s.Height + 2);
                    g.DrawString(tip, Font, Brushes.White, tx, ty);
                }
            }
        }

        // Playhead.
        if (_playheadSec >= 0)
        {
            float x = XOf(Math.Min(_playheadSec, _lengthSec));
            using var ph = new Pen(Color.FromArgb(255, 210, 90), 1.5f);
            g.DrawLine(ph, x, plot.Top, x, plot.Bottom);
            double hz = _program.HzAt(_playheadSec);
            string now = $"{hz:0.0} Hz {BeatProgram.BandName(hz)}";
            var s = g.MeasureString(now, Font);
            using var phText = new SolidBrush(Color.FromArgb(255, 210, 90));
            g.DrawString(now, Font, phText, Math.Clamp(x + 4, plot.Left, plot.Right - s.Width), plot.Top + 2);
        }

        using var border = new Pen(Color.FromArgb(70, 76, 96));
        g.DrawRectangle(border, plot.X, plot.Y, plot.Width, plot.Height);
    }

    private BeatNode? NodeNear(Point p)
    {
        BeatNode? best = null;
        double bestD = 10;
        foreach (var n in _program.Nodes)
        {
            double d = Math.Sqrt(Math.Pow(XOf(n.TimeSec) - p.X, 2) + Math.Pow(YOf(n.Hz) - p.Y, 2));
            if (d < bestD) { bestD = d; best = n; }
        }
        return best;
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        Focus();
        var near = NodeNear(e.Location);
        if (e.Button == MouseButtons.Right)
        {
            if (near != null && _program.Nodes.Count > 1)
            {
                _program.Nodes.Remove(near);
                _hover = null;
                Invalidate();
                ProgramChanged?.Invoke(this, EventArgs.Empty);
            }
            return;
        }
        if (e.Button != MouseButtons.Left || !Plot.Contains(e.Location) && near == null) return;
        if (near == null)
        {
            near = new BeatNode(TimeAt(e.X), HzAt(e.Y));
            _program.Nodes.Add(near);
            _program.Sort();
            ProgramChanged?.Invoke(this, EventArgs.Empty);
        }
        _dragging = near;
        Capture = true;
        Invalidate();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (_dragging != null)
        {
            _dragging.TimeSec = Math.Round(TimeAt(e.X), 1);
            _dragging.Hz = HzAt(e.Y);
            _program.Sort();
            Invalidate();
            return;
        }
        var h = NodeNear(e.Location);
        if (h != _hover) { _hover = h; Cursor = h != null ? Cursors.Hand : Cursors.Cross; Invalidate(); }
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (_dragging != null)
        {
            _dragging = null;
            Capture = false;
            Invalidate();
            ProgramChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        if (_hover != null) { _hover = null; Invalidate(); }
    }
}
