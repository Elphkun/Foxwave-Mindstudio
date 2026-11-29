using System.Drawing.Drawing2D;
using System.Globalization;
using MindStudio.Engine;

namespace MindStudio.App;

/// <summary>
/// The timeline graph: beat rate (Hz, log scale) against time.
/// Click empty space to add a point, drag a point to move it, double-click a point to type its Hz and time,
/// right-click a point to delete it. Ctrl+Z / Ctrl+Y undo and redo these edits.
/// The mouse wheel zooms the time axis around the cursor; Shift+wheel or the scroll bar pans; Home (or
/// double-clicking the time axis) shows the whole session again.
/// </summary>
internal sealed class BeatProgramEditor : Control
{
    private const int PadLeft = 52, PadRight = 16, PadTop = 12, PadBottom = 28;
    private const float NodeRadius = 6f;

    /// <summary>The narrowest the view can zoom to, in seconds (or the whole session if it is shorter).</summary>
    private const double MinViewSec = 10;

    /// <summary>The smallest gap the time box keeps from the neighbouring points, so their order stays clear.</summary>
    private const double NeighbourGapSec = 0.1;

    private BeatProgram _program = new();
    private double _lengthSec = 600;
    private double _playheadSec = -1;
    private BeatNode? _dragging;
    private BeatNode? _hover;
    private (double TimeSec, double Hz) _dragStart;

    // The visible stretch of the time axis (the whole session unless zoomed in).
    private double _viewStart, _viewLen = 600;
    private readonly HScrollBar _scroll;
    private bool _syncingScroll;
    private long _lastPanTick;

    public event EventHandler? ProgramChanged;

    /// <summary>The time axis under the graph was clicked or dragged along: jump playback to this many seconds.</summary>
    public event EventHandler<double>? SeekRequested;

    private bool _scrubbing;

    /// <summary>True when the point is on the time-axis strip below the graph (where clicking seeks).</summary>
    private bool OnTimeAxis(Point p)
    {
        var plot = Plot;
        return p.Y > plot.Bottom && p.Y <= Height - ScrollHeight && p.X >= plot.Left - 4 && p.X <= plot.Right + 4;
    }

    public BeatProgramEditor()
    {
        DoubleBuffered = true;
        SetStyle(ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
        BackColor = Color.FromArgb(22, 24, 32);
        Font = new Font("Segoe UI", 8.5f);
        MinimumSize = new Size(300, 180);

        _scroll = new HScrollBar { Dock = DockStyle.Bottom, Visible = false, TabStop = false };
        _scroll.Scroll += (_, _) =>
        {
            if (_syncingScroll) return;
            _viewStart = _scroll.Value / 10.0;
            _lastPanTick = Environment.TickCount64;
            ClampView(updateScroll: false);
            Invalidate();
        };
        Controls.Add(_scroll);
    }

    public BeatProgram Program
    {
        get => _program;
        set
        {
            _program = value;
            _program.Sort();
            // A new program from outside (preset, session, length change) starts a fresh history.
            _undo.Clear();
            _redo.Clear();
            Invalidate();
        }
    }

    // ───────────── undo / redo (one snapshot of all points per user action) ─────────────

    private const int MaxHistory = 200;
    private readonly List<List<(double TimeSec, double Hz)>> _undo = new(), _redo = new();
    private List<(double TimeSec, double Hz)>? _dragUndo;
    private bool _popupOpen;

    public bool CanUndo => _undo.Count > 0;
    public bool CanRedo => _redo.Count > 0;

    /// <summary>True while a point is being dragged or its popup is open; undo/redo waits until then.</summary>
    public bool IsEditing => _dragging != null || _popupOpen;

    private List<(double TimeSec, double Hz)> Snapshot() => _program.Nodes.Select(n => (n.TimeSec, n.Hz)).ToList();

    private void PushUndo(List<(double TimeSec, double Hz)> before)
    {
        _undo.Add(before);
        if (_undo.Count > MaxHistory) _undo.RemoveAt(0);
        _redo.Clear();
    }

    public bool Undo()
    {
        if (IsEditing || _undo.Count == 0) return false;
        _redo.Add(Snapshot());
        var s = _undo[^1];
        _undo.RemoveAt(_undo.Count - 1);
        Restore(s);
        return true;
    }

    public bool Redo()
    {
        if (IsEditing || _redo.Count == 0) return false;
        _undo.Add(Snapshot());
        var s = _redo[^1];
        _redo.RemoveAt(_redo.Count - 1);
        Restore(s);
        return true;
    }

    /// <summary>Rebuilds the points in place, so the session (which shares this program) sees the change too.</summary>
    private void Restore(List<(double TimeSec, double Hz)> s)
    {
        _program.Nodes.Clear();
        _program.Nodes.AddRange(s.Select(p => new BeatNode(p.TimeSec, p.Hz)));
        _program.Sort();
        _hover = null;
        _dragging = null;
        Invalidate();
        ProgramChanged?.Invoke(this, EventArgs.Empty);
    }

    public double LengthSec
    {
        get => _lengthSec;
        set => SetLength(value, 1.0);
    }

    /// <summary>
    /// Changes the session length. Showing everything keeps showing everything; a zoomed view is stretched by
    /// <paramref name="viewScale"/> (so it stays on the same music after a rescale) and kept inside the new length.
    /// </summary>
    private void SetLength(double seconds, double viewScale)
    {
        bool whole = !Zoomed;
        _lengthSec = Math.Max(1, seconds);
        if (whole) { _viewStart = 0; _viewLen = _lengthSec; }
        else { _viewStart *= viewScale; _viewLen *= viewScale; }
        ClampView();
        Invalidate();
    }

    /// <summary>
    /// The session got longer or shorter (songs added or removed, length changed): stretch every point in
    /// proportion, and the undo history with it, so Ctrl+Z still works on the new timeline.
    /// </summary>
    public void Rescale(double oldLengthSec, double newLengthSec)
    {
        double k = 1.0;
        if (oldLengthSec > 0 && newLengthSec > 0 && Math.Abs(newLengthSec - oldLengthSec) > 1e-9)
        {
            k = newLengthSec / oldLengthSec;
            _program.Rescale(oldLengthSec, newLengthSec);
            foreach (var list in new[] { _undo, _redo })
                for (int i = 0; i < list.Count; i++)
                    list[i] = list[i].Select(p => (p.TimeSec * k, p.Hz)).ToList();
        }
        SetLength(newLengthSec, k);
    }

    /// <summary>Song starts drawn as thin markers (empty when there's no playlist).</summary>
    public IReadOnlyList<(double StartSec, string Title)> SongMarkers
    {
        get => _markers;
        set { _markers = value ?? Array.Empty<(double, string)>(); Invalidate(); }
    }
    private IReadOnlyList<(double StartSec, string Title)> _markers = Array.Empty<(double, string)>();

    /// <summary>The song playing at <paramref name="t"/>, if any.</summary>
    private string? SongAt(double t)
    {
        string? name = null;
        foreach (var m in _markers) if (m.StartSec <= t + 1e-6) name = m.Title;
        return name;
    }

    /// <summary>
    /// Negative hides the playhead. When zoomed in and the playhead runs (or jumps) off the visible stretch,
    /// the view pages along with it, unless the user scrolled or zoomed in the last few seconds, or had
    /// already moved the view away from the playhead.
    /// </summary>
    public double PlayheadSec
    {
        get => _playheadSec;
        set
        {
            bool wasVisible = _playheadSec >= 0 && InView(_playheadSec);
            _playheadSec = value;
            if (Zoomed && value >= 0 && wasVisible && !InView(value) && !IsEditing && !_scrubbing
                && Environment.TickCount64 - _lastPanTick > 3000)
            {
                _viewStart = value - 0.1 * _viewLen;
                ClampView();
            }
            Invalidate();
        }
    }

    // ───────────── zoom and scroll ─────────────

    /// <summary>True when only part of the session is shown.</summary>
    public bool Zoomed => _viewLen < _lengthSec - 1e-6;

    private double ViewEnd => _viewStart + _viewLen;
    private bool InView(double t) => t >= _viewStart - 1e-6 && t <= ViewEnd + 1e-6;
    private int ScrollHeight => _scroll.Visible ? _scroll.Height : 0;

    /// <summary>Shows the whole session again.</summary>
    public void ZoomToFit()
    {
        _viewStart = 0;
        _viewLen = _lengthSec;
        ClampView();
        Invalidate();
    }

    /// <summary>Keeps the view inside the session and no narrower than the minimum, and syncs the scroll bar.</summary>
    private void ClampView(bool updateScroll = true)
    {
        _viewLen = Math.Clamp(_viewLen, Math.Min(MinViewSec, _lengthSec), _lengthSec);
        _viewStart = Math.Clamp(_viewStart, 0, _lengthSec - _viewLen);
        if (!updateScroll) return;

        _syncingScroll = true;
        try
        {
            bool zoomed = Zoomed;
            if (zoomed)
            {
                // Tenths of a second: two hours is 72,000 steps, well inside the scroll bar's range.
                int large = Math.Max(1, (int)Math.Round(_viewLen * 10));
                _scroll.Minimum = 0;
                _scroll.Maximum = Math.Max(large, (int)Math.Ceiling(_lengthSec * 10));
                _scroll.LargeChange = large;
                _scroll.SmallChange = Math.Max(1, large / 10);
                _scroll.Value = Math.Clamp((int)Math.Round(_viewStart * 10), 0, Math.Max(0, _scroll.Maximum - large + 1));
            }
            if (_scroll.Visible != zoomed) _scroll.Visible = zoomed;
        }
        finally { _syncingScroll = false; }
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);
        if (e is HandledMouseEventArgs h) h.Handled = true; // don't let a parent scroll as well
        double notches = e.Delta / 120.0;
        if (notches == 0) return;
        var plot = Plot;

        if ((ModifierKeys & Keys.Shift) != 0)
        {
            // Pan: wheel down moves later in the session, a tenth of the view per notch.
            if (!Zoomed) return;
            _viewStart -= notches * 0.1 * _viewLen;
        }
        else
        {
            // Zoom around the time under the cursor, so that moment stays put.
            double frac = Math.Clamp((e.X - plot.Left) / plot.Width, 0, 1);
            double anchor = _viewStart + frac * _viewLen;
            _viewLen /= Math.Pow(1.25, notches);
            _viewLen = Math.Clamp(_viewLen, Math.Min(MinViewSec, _lengthSec), _lengthSec);
            _viewStart = anchor - frac * _viewLen;
        }
        _lastPanTick = Environment.TickCount64;
        ClampView();
        _hover = NodeNear(e.Location);
        Invalidate();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.KeyCode == Keys.Home && e.Modifiers == Keys.None && Zoomed)
        {
            ZoomToFit();
            e.Handled = true;
        }
    }

    // ───────────── mapping between time/Hz and pixels ─────────────

    private RectangleF Plot => new(PadLeft, PadTop,
        Math.Max(10, Width - PadLeft - PadRight),
        Math.Max(10, Height - PadTop - PadBottom - ScrollHeight));

    private static readonly double LogMin = Math.Log(BeatProgram.MinHz), LogMax = Math.Log(BeatProgram.MaxHz);

    private float XOf(double t) { var p = Plot; return p.Left + (float)((t - _viewStart) / _viewLen) * p.Width; }
    private float YOf(double hz) { var p = Plot; return p.Bottom - (float)((Math.Log(hz) - LogMin) / (LogMax - LogMin)) * p.Height; }

    /// <summary>The time under an x position, kept within what's on screen.</summary>
    private double TimeAt(float x)
    {
        var p = Plot;
        return Math.Clamp(_viewStart + (x - p.Left) / p.Width * _viewLen, _viewStart, Math.Min(ViewEnd, _lengthSec));
    }

    private double HzAt(float y)
    {
        var p = Plot;
        double f = Math.Clamp((p.Bottom - y) / p.Height, 0, 1);
        return Math.Round(Math.Exp(LogMin + f * (LogMax - LogMin)), 2);
    }

    /// <summary>Where the drawn beat line crosses time <paramref name="t"/> (straight on screen between points).</summary>
    private float LineYAt(double t)
    {
        var n = _program.Nodes;
        if (t <= n[0].TimeSec) return YOf(n[0].Hz);
        for (int i = 1; i < n.Count; i++)
        {
            if (t <= n[i].TimeSec)
            {
                double span = n[i].TimeSec - n[i - 1].TimeSec;
                float f = span <= 0 ? 1f : (float)((t - n[i - 1].TimeSec) / span);
                float y0 = YOf(n[i - 1].Hz), y1 = YOf(n[i].Hz);
                return y0 + (y1 - y0) * f;
            }
        }
        return YOf(n[^1].Hz);
    }

    /// <summary>m:ss, or h:mm:ss from an hour on, with tenths when the time isn't whole.</summary>
    internal static string FormatTime(double sec)
    {
        long tenths = (long)Math.Round(Math.Max(0, sec) * 10);
        long whole = tenths / 10, h = whole / 3600, m = whole / 60 % 60, s = whole % 60;
        string text = h > 0 ? $"{h}:{m:00}:{s:00}" : $"{whole / 60}:{s:00}";
        return tenths % 10 != 0 ? $"{text}.{tenths % 10}" : text;
    }

    /// <summary>Reads "90", "1:30", "1:30.5" or "1:02:03.4" (a comma works as the decimal point too).</summary>
    internal static bool TryParseTime(string text, out double sec)
    {
        sec = 0;
        var parts = text.Trim().Replace(',', '.').Split(':');
        if (parts.Length is < 1 or > 3) return false;
        for (int i = 0; i < parts.Length; i++)
        {
            string p = parts[i].Trim();
            bool last = i == parts.Length - 1;
            if (p.Length == 0) return false;
            if (!double.TryParse(p, last ? NumberStyles.AllowDecimalPoint : NumberStyles.None, CultureInfo.InvariantCulture, out double v))
                return false;
            if (i > 0 && v >= 60) return false; // minutes and seconds after a colon stay under 60
            sec = sec * 60 + v;
        }
        return !double.IsNaN(sec) && !double.IsInfinity(sec);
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
        using var noWrap = new StringFormat { Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap };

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

        // Time grid over what's on screen: pick a step that gives roughly 5 to 10 labels.
        double[] steps = { 1, 2, 5, 10, 15, 30, 60, 120, 300, 600, 900, 1800, 3600, 7200 };
        double step = steps.FirstOrDefault(st => _viewLen / st <= 10, 14400);
        for (double t = Math.Ceiling(_viewStart / step - 1e-9) * step; t <= ViewEnd + 1e-6; t += step)
        {
            float x = XOf(t);
            g.DrawLine(grid, x, plot.Top, x, plot.Bottom);
            string label = FormatTime(t);
            var s = g.MeasureString(label, Font);
            g.DrawString(label, Font, text, SafeClamp(x - s.Width / 2, 0, Width - s.Width), plot.Bottom + 6);
        }

        // Everything tied to time stays inside the graph when zoomed in.
        var oldClip = g.Clip;
        g.SetClip(plot);

        // Song starts: a thin dashed line each, named along the bottom edge (cut short before the next song).
        // A song that began before the visible stretch keeps its name at the left edge.
        if (_markers.Count > 1 || (_markers.Count == 1 && _markers[0].StartSec > 0))
        {
            using var mark = new Pen(Color.FromArgb(110, 200, 200, 220), 1f) { DashStyle = DashStyle.Dash };
            using var markText = new SolidBrush(Color.FromArgb(200, 205, 215));
            for (int i = 0; i < _markers.Count; i++)
            {
                double start = _markers[i].StartSec, end = i + 1 < _markers.Count ? _markers[i + 1].StartSec : _lengthSec;
                if (end <= _viewStart || start >= ViewEnd) continue;
                float x = Math.Max(XOf(start), plot.Left);
                float next = Math.Min(XOf(end), plot.Right);
                if (start > 0 && InView(start)) g.DrawLine(mark, x, plot.Top, x, plot.Bottom);
                float room = next - x - 6;
                if (room < 24) continue;
                string label = $"{i + 1}. {_markers[i].Title}";
                var size = g.MeasureString(label, Font);
                var box = new RectangleF(x + 3, plot.Bottom - size.Height - 2, Math.Min(room, size.Width + 2), size.Height);
                g.DrawString(label, Font, markText, box, noWrap);
            }
        }

        // The beat line, held flat before the first and after the last point. Only the part on screen is built,
        // so very deep zooms on long sessions never hand GDI+ huge coordinates.
        var nodes = _program.Nodes;
        if (nodes.Count > 0)
        {
            var pts = new List<PointF> { new(plot.Left, LineYAt(_viewStart)) };
            pts.AddRange(nodes.Where(n => n.TimeSec > _viewStart && n.TimeSec < ViewEnd).Select(n => new PointF(XOf(n.TimeSec), YOf(n.Hz))));
            pts.Add(new PointF(plot.Right, LineYAt(ViewEnd)));
            using var line = new Pen(Color.FromArgb(120, 200, 255), 2.2f);
            g.DrawLines(line, pts.ToArray());

            // Points may overhang the graph edge by their radius (the first one sits right on it).
            g.SetClip(RectangleF.Inflate(plot, NodeRadius + 1, NodeRadius + 1));
            BeatNode? tipNode = null;
            foreach (var n in nodes)
            {
                if (!InView(n.TimeSec)) continue;
                float x = XOf(n.TimeSec), y = YOf(n.Hz);
                bool hot = n == _hover || n == _dragging;
                if (hot) tipNode = n;
                using var fill = new SolidBrush(hot ? Color.White : Color.FromArgb(120, 200, 255));
                g.FillEllipse(fill, x - NodeRadius, y - NodeRadius, NodeRadius * 2, NodeRadius * 2);
            }
            g.Clip = oldClip;

            if (tipNode != null)
            {
                float x = XOf(tipNode.TimeSec), y = YOf(tipNode.Hz);
                string tip = $"{tipNode.Hz:0.##} Hz {BeatProgram.BandName(tipNode.Hz)} at {FormatTime(tipNode.TimeSec)}";
                var s = g.MeasureString(tip, Font);
                float tx = SafeClamp(x + 10, plot.Left, plot.Right - s.Width);
                float ty = Math.Max(plot.Top, y - s.Height - 8);
                using var bg = new SolidBrush(Color.FromArgb(220, 10, 12, 18));
                g.FillRectangle(bg, tx - 3, ty - 1, s.Width + 6, s.Height + 2);
                g.DrawString(tip, Font, Brushes.White, tx, ty);
            }
        }
        g.Clip = oldClip;
        oldClip.Dispose();

        // Which stretch is shown, while zoomed in.
        if (Zoomed)
        {
            string zoom = $"{FormatTime(_viewStart)} – {FormatTime(ViewEnd)} · Home shows all";
            var s = g.MeasureString(zoom, Font);
            float w = Math.Min(s.Width + 2, Math.Max(1, plot.Width - 8));
            using var bg = new SolidBrush(Color.FromArgb(200, 10, 12, 18));
            g.FillRectangle(bg, plot.Left + 4, plot.Bottom - s.Height - 22, w + 4, s.Height + 2);
            g.DrawString(zoom, Font, text, new RectangleF(plot.Left + 6, plot.Bottom - s.Height - 21, w, s.Height), noWrap);
        }

        // Playhead.
        if (_playheadSec >= 0 && InView(Math.Min(_playheadSec, _lengthSec)))
        {
            float x = XOf(Math.Min(_playheadSec, _lengthSec));
            using var ph = new Pen(Color.FromArgb(255, 210, 90), 1.5f);
            g.DrawLine(ph, x, plot.Top, x, plot.Bottom);
            double hz = _program.HzAt(_playheadSec);
            string now = $"{hz:0.0} Hz {BeatProgram.BandName(hz)}";
            if (SongAt(_playheadSec) is { } song) now += $" · {song}";
            var s = g.MeasureString(now, Font);
            using var phText = new SolidBrush(Color.FromArgb(255, 210, 90));
            // Never wider than the graph: long song names are cut short with "…".
            float w = Math.Min(s.Width + 2, Math.Max(1, plot.Width - 4));
            var box = new RectangleF(SafeClamp(x + 4, plot.Left + 2, plot.Right - w - 2), plot.Top + 2, w, s.Height);
            // A dark backing, so the reading stays clear over the band names on the right.
            using var phBack = new SolidBrush(Color.FromArgb(220, 10, 12, 18));
            g.FillRectangle(phBack, box.X - 3, box.Y - 1, box.Width + 6, box.Height + 2);
            g.DrawString(now, Font, phText, box, noWrap);
        }

        using var border = new Pen(Color.FromArgb(70, 76, 96));
        g.DrawRectangle(border, plot.X, plot.Y, plot.Width, plot.Height);
    }

    /// <summary>Like Math.Clamp, but when the room is too small (hi below lo) it pins to lo instead of throwing.</summary>
    private static float SafeClamp(float v, float lo, float hi) => hi < lo ? lo : Math.Clamp(v, lo, hi);

    private BeatNode? NodeNear(Point p)
    {
        BeatNode? best = null;
        double bestD = 10;
        foreach (var n in _program.Nodes)
        {
            if (!InView(n.TimeSec)) continue;
            double d = Math.Sqrt(Math.Pow(XOf(n.TimeSec) - p.X, 2) + Math.Pow(YOf(n.Hz) - p.Y, 2));
            if (d < bestD) { bestD = d; best = n; }
        }
        return best;
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        Focus();
        if (e.Button == MouseButtons.Left && OnTimeAxis(e.Location))
        {
            // Click (or drag along) the time axis to jump there.
            _scrubbing = true;
            Capture = true;
            SeekRequested?.Invoke(this, TimeAt(e.X));
            return;
        }
        var near = NodeNear(e.Location);
        if (e.Button == MouseButtons.Right)
        {
            if (near != null && _program.Nodes.Count > 1)
            {
                PushUndo(Snapshot());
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
            // Adding is one undo step, and the drag that follows this same press merges into it.
            PushUndo(Snapshot());
            _dragUndo = null;
            near = new BeatNode(Math.Round(TimeAt(e.X), 1), HzAt(e.Y));
            _program.Nodes.Add(near);
            _program.Sort();
            ProgramChanged?.Invoke(this, EventArgs.Empty);
        }
        else _dragUndo = Snapshot(); // pushed on mouse-up only if the point really moved
        _dragging = near;
        _dragStart = (near.TimeSec, near.Hz);
        Capture = true;
        Invalidate();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (_scrubbing)
        {
            SeekRequested?.Invoke(this, TimeAt(e.X));
            return;
        }
        if (_dragging != null)
        {
            _dragging.TimeSec = Math.Round(TimeAt(e.X), 1);
            _dragging.Hz = HzAt(e.Y);
            _program.Sort();
            Invalidate();
            return;
        }
        var h = NodeNear(e.Location);
        if (h != _hover) { _hover = h; Invalidate(); }
        Cursor = h != null || OnTimeAxis(e.Location) ? Cursors.Hand : Cursors.Cross;
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (_scrubbing)
        {
            _scrubbing = false;
            Capture = false;
            return;
        }
        if (_dragging != null)
        {
            // Only re-render if the point actually moved; a plain click (or the first half of a double-click) changes nothing.
            bool moved = _dragging.TimeSec != _dragStart.TimeSec || _dragging.Hz != _dragStart.Hz;
            _dragging = null;
            Capture = false;
            if (moved && _dragUndo != null) PushUndo(_dragUndo);
            _dragUndo = null;
            Invalidate();
            if (moved) ProgramChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        if (_hover != null) { _hover = null; Invalidate(); }
    }

    protected override void OnMouseDoubleClick(MouseEventArgs e)
    {
        base.OnMouseDoubleClick(e);
        if (e.Button != MouseButtons.Left) return;
        if (OnTimeAxis(e.Location))
        {
            if (Zoomed) ZoomToFit();
            return;
        }
        var node = NodeNear(e.Location);
        if (node != null) ShowPointEditor(node);
    }

    /// <summary>
    /// A tiny popup next to the node for typing an exact beat rate (0.5..40 Hz) and time. The time stays between
    /// the neighbouring points (a tenth of a second clear of them) or the session's start and end, so editing
    /// never reorders points. Tab switches boxes, Up/Down step (Hz by 0.5, time by 1 s, Shift for 10 s),
    /// Enter or clicking away applies both as one undo step, Esc cancels both.
    /// </summary>
    private void ShowPointEditor(BeatNode node)
    {
        // Stop any drag the double-click's first click started.
        _dragging = null;
        Capture = false;

        int index = _program.Nodes.IndexOf(node);
        bool hasPrev = index > 0, hasNext = index >= 0 && index < _program.Nodes.Count - 1;
        double lo = hasPrev ? _program.Nodes[index - 1].TimeSec + NeighbourGapSec : 0;
        double hi = hasNext ? _program.Nodes[index + 1].TimeSec - NeighbourGapSec : _lengthSec;
        if (hi < lo) lo = hi = node.TimeSec; // packed too tightly to move: the time stays as it is
        double Fit(double t)
        {
            // Tenths, but never past a limit (the limits themselves may not be whole tenths).
            double r = Math.Round(t, 1);
            return Math.Clamp(r, lo, hi);
        }

        var num = new NumericUpDown
        {
            Minimum = (decimal)BeatProgram.MinHz,
            Maximum = (decimal)BeatProgram.MaxHz,
            DecimalPlaces = 2,
            Increment = 0.5m,
            Width = 64,
            Value = (decimal)Math.Clamp(node.Hz, BeatProgram.MinHz, BeatProgram.MaxHz),
            Margin = new Padding(0, 2, 4, 0),
        };
        var at = new Label { Text = "Hz  at", AutoSize = true, Margin = new Padding(0, 6, 4, 0) };
        var time = new TextBox { Width = 72, Text = FormatTime(node.TimeSec), Margin = new Padding(0, 2, 4, 0) };
        var range = new Label
        {
            Text = $"({FormatTime(lo)}–{FormatTime(hi)} · {BeatProgram.MinHz:0.#}–{BeatProgram.MaxHz:0} Hz)",
            AutoSize = true,
            ForeColor = SystemColors.GrayText,
            Margin = new Padding(0, 6, 0, 0),
        };
        var row = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Padding = new Padding(4), Margin = Padding.Empty };
        row.Controls.Add(num);
        row.Controls.Add(at);
        row.Controls.Add(time);
        row.Controls.Add(range);

        var host = new ToolStripControlHost(row) { Margin = Padding.Empty, Padding = Padding.Empty, AutoSize = true };
        var popup = new KeyRoutingDropDown { Padding = Padding.Empty, AutoClose = true, DropShadowEnabled = true };
        popup.Items.Add(host);

        // Untouched text keeps the exact time (a stretched session can leave points between tenths).
        string shown = time.Text;
        double ReadTime() =>
            time.Text.Trim() == shown ? node.TimeSec
            : TryParseTime(time.Text, out double t) ? Fit(t) : node.TimeSec;
        void StepTime(double by)
        {
            time.Text = FormatTime(Fit(ReadTime() + by));
            time.SelectAll();
        }
        void FocusBox(Control box)
        {
            box.Focus();
            if (box is TextBox tb) tb.SelectAll(); else num.Select(0, num.Text.Length);
        }

        bool cancelled = false;
        // The drop-down would otherwise treat these as menu keys (Esc closes it before the box sees it,
        // Up/Down and Tab move between items), so it routes them here first.
        popup.KeyHandler = keyData =>
        {
            var mods = keyData & Keys.Modifiers;
            if ((mods & (Keys.Control | Keys.Alt)) != 0) return false;
            bool shift = mods == Keys.Shift;
            bool inTime = time.Focused;
            switch (keyData & Keys.KeyCode)
            {
                case Keys.Enter: popup.Close(ToolStripDropDownCloseReason.Keyboard); return true;
                case Keys.Escape: cancelled = true; popup.Close(ToolStripDropDownCloseReason.Keyboard); return true;
                case Keys.Tab: FocusBox(inTime ? num : time); return true;
                case Keys.Up when inTime: StepTime(shift ? 10 : 1); return true;
                case Keys.Down when inTime: StepTime(shift ? -10 : -1); return true;
                case Keys.Up: CommitTyped(num); num.UpButton(); num.Select(0, num.Text.Length); return true;
                case Keys.Down: CommitTyped(num); num.DownButton(); num.Select(0, num.Text.Length); return true;
                default: return false;
            }
        };
        popup.Closed += (_, _) =>
        {
            _popupOpen = false;
            if (!cancelled)
            {
                double hz = TryReadHz(num, out double typed) ? typed : node.Hz;
                double t = ReadTime(); // unreadable text keeps the old time
                bool hzChanged = Math.Abs(hz - node.Hz) > 1e-9, timeChanged = Math.Abs(t - node.TimeSec) > 1e-9;
                if (hzChanged || timeChanged)
                {
                    PushUndo(Snapshot());
                    node.Hz = hz;
                    node.TimeSec = t;
                    _program.Sort();
                    Invalidate();
                    ProgramChanged?.Invoke(this, EventArgs.Empty);
                }
            }
            // Dispose after the close finishes; if the window is already going away, just dispose now.
            if (IsHandleCreated && !IsDisposed && !Disposing) BeginInvoke(popup.Dispose);
            else popup.Dispose();
        };

        var where = new Point((int)XOf(node.TimeSec) + 10, (int)YOf(node.Hz) + 10);
        _popupOpen = true;
        popup.Show(this, where);
        FocusBox(num);
    }

    /// <summary>
    /// A drop-down that hands keys (without Ctrl or Alt) to <see cref="KeyHandler"/> before its own menu
    /// handling, so the hosted input boxes behave like normal boxes.
    /// </summary>
    private sealed class KeyRoutingDropDown : ToolStripDropDown
    {
        public Func<Keys, bool>? KeyHandler { get; set; }

        private bool Route(Keys keyData) =>
            (keyData & (Keys.Control | Keys.Alt)) == Keys.None && KeyHandler?.Invoke(keyData) == true;

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData) =>
            Route(keyData) || base.ProcessCmdKey(ref msg, keyData);

        protected override bool ProcessDialogKey(Keys keyData) =>
            Route(keyData) || base.ProcessDialogKey(keyData);
    }

    /// <summary>Makes the box's Value match what was typed, so arrow steps start from the typed number.</summary>
    private static void CommitTyped(NumericUpDown num)
    {
        if (TryReadHz(num, out double hz)) num.Value = (decimal)hz;
    }

    /// <summary>Reads what was typed, even if the box hasn't committed it yet, and keeps it within range.</summary>
    private static bool TryReadHz(NumericUpDown num, out double hz)
    {
        string text = num.Text.Trim().Replace(',', '.');
        if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out hz)
            || double.TryParse(num.Text, out hz))
        {
            hz = Math.Round(Math.Clamp(hz, BeatProgram.MinHz, BeatProgram.MaxHz), 2);
            return true;
        }
        hz = 0;
        return false;
    }
}
