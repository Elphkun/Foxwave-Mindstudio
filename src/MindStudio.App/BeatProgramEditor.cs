using System.Drawing.Drawing2D;
using MindStudio.Engine;

namespace MindStudio.App;

/// <summary>
/// The timeline graph: beat rate (Hz, log scale) against time.
/// Click empty space to add a point, drag a point to move it, double-click a point to type its Hz,
/// right-click a point to delete it. Ctrl+Z / Ctrl+Y undo and redo these edits.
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
    private (double TimeSec, double Hz) _dragStart;

    public event EventHandler? ProgramChanged;

    /// <summary>The time axis under the graph was clicked or dragged along: jump playback to this many seconds.</summary>
    public event EventHandler<double>? SeekRequested;

    private bool _scrubbing;

    /// <summary>True when the point is on the time-axis strip below the graph (where clicking seeks).</summary>
    private bool OnTimeAxis(Point p)
    {
        var plot = Plot;
        return p.Y > plot.Bottom && p.Y <= Height && p.X >= plot.Left - 4 && p.X <= plot.Right + 4;
    }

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

    /// <summary>True while a point is being dragged or its Hz popup is open; undo/redo waits until then.</summary>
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
        set { _lengthSec = Math.Max(1, value); Invalidate(); }
    }

    /// <summary>
    /// The session got longer or shorter (songs added or removed, length changed): stretch every point in
    /// proportion, and the undo history with it, so Ctrl+Z still works on the new timeline.
    /// </summary>
    public void Rescale(double oldLengthSec, double newLengthSec)
    {
        if (oldLengthSec > 0 && newLengthSec > 0 && Math.Abs(newLengthSec - oldLengthSec) > 1e-9)
        {
            double k = newLengthSec / oldLengthSec;
            _program.Rescale(oldLengthSec, newLengthSec);
            foreach (var list in new[] { _undo, _redo })
                for (int i = 0; i < list.Count; i++)
                    list[i] = list[i].Select(p => (p.TimeSec * k, p.Hz)).ToList();
        }
        LengthSec = newLengthSec;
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

        // Song starts: a thin dashed line each, named along the bottom edge (cut short before the next song).
        if (_markers.Count > 1 || (_markers.Count == 1 && _markers[0].StartSec > 0))
        {
            using var mark = new Pen(Color.FromArgb(110, 200, 200, 220), 1f) { DashStyle = DashStyle.Dash };
            using var markText = new SolidBrush(Color.FromArgb(200, 205, 215));
            for (int i = 0; i < _markers.Count; i++)
            {
                float x = XOf(_markers[i].StartSec);
                float next = i + 1 < _markers.Count ? XOf(_markers[i + 1].StartSec) : plot.Right;
                if (_markers[i].StartSec > 0) g.DrawLine(mark, x, plot.Top, x, plot.Bottom);
                float room = next - x - 6;
                if (room < 24) continue;
                string label = $"{i + 1}. {_markers[i].Title}";
                var size = g.MeasureString(label, Font);
                var box = new RectangleF(x + 3, plot.Bottom - size.Height - 2, Math.Min(room, size.Width + 2), size.Height);
                g.DrawString(label, Font, markText, box, new StringFormat { Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap });
            }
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
                    float tx = SafeClamp(x + 10, plot.Left, plot.Right - s.Width);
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
            if (SongAt(_playheadSec) is { } song) now += $" · {song}";
            var s = g.MeasureString(now, Font);
            using var phText = new SolidBrush(Color.FromArgb(255, 210, 90));
            // Never wider than the graph: long song names are cut short with "…".
            float w = Math.Min(s.Width + 2, Math.Max(1, plot.Width - 4));
            var box = new RectangleF(SafeClamp(x + 4, plot.Left, plot.Right - w), plot.Top + 2, w, s.Height);
            using var fmt = new StringFormat { Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap };
            g.DrawString(now, Font, phText, box, fmt);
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
            near = new BeatNode(TimeAt(e.X), HzAt(e.Y));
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
        var node = NodeNear(e.Location);
        if (node != null) ShowHzEditor(node);
    }

    /// <summary>
    /// A tiny popup next to the node for typing an exact beat rate (0.5..40 Hz).
    /// Enter or clicking away applies it; Esc cancels.
    /// </summary>
    private void ShowHzEditor(BeatNode node)
    {
        // Stop any drag the double-click's first click started.
        _dragging = null;
        Capture = false;

        var num = new NumericUpDown
        {
            Minimum = (decimal)BeatProgram.MinHz,
            Maximum = (decimal)BeatProgram.MaxHz,
            DecimalPlaces = 2,
            Increment = 0.5m,
            Width = 70,
            Value = (decimal)Math.Clamp(node.Hz, BeatProgram.MinHz, BeatProgram.MaxHz),
            Margin = new Padding(0, 2, 4, 0),
        };
        var label = new Label
        {
            Text = $"Hz at {TimeSpan.FromSeconds(node.TimeSec):m\\:ss}  ({BeatProgram.MinHz:0.#}–{BeatProgram.MaxHz:0} Hz)",
            AutoSize = true,
            Margin = new Padding(0, 6, 0, 0),
        };
        var row = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Padding = new Padding(4), Margin = Padding.Empty };
        row.Controls.Add(num);
        row.Controls.Add(label);

        var host = new ToolStripControlHost(row) { Margin = Padding.Empty, Padding = Padding.Empty, AutoSize = true };
        var popup = new KeyRoutingDropDown { Padding = Padding.Empty, AutoClose = true, DropShadowEnabled = true };
        popup.Items.Add(host);

        bool cancelled = false;
        // The drop-down would otherwise treat these as menu keys (Esc closes it before the box sees it,
        // Up/Down navigate items), so it routes them here first.
        popup.KeyHandler = key =>
        {
            switch (key)
            {
                case Keys.Enter: popup.Close(ToolStripDropDownCloseReason.Keyboard); return true;
                case Keys.Escape: cancelled = true; popup.Close(ToolStripDropDownCloseReason.Keyboard); return true;
                case Keys.Up: CommitTyped(num); num.UpButton(); num.Select(0, num.Text.Length); return true;
                case Keys.Down: CommitTyped(num); num.DownButton(); num.Select(0, num.Text.Length); return true;
                default: return false;
            }
        };
        popup.Closed += (_, _) =>
        {
            _popupOpen = false;
            if (!cancelled && TryReadHz(num, out double hz) && Math.Abs(hz - node.Hz) > 1e-9)
            {
                PushUndo(Snapshot());
                node.Hz = hz;
                Invalidate();
                ProgramChanged?.Invoke(this, EventArgs.Empty);
            }
            // Dispose after the close finishes; if the window is already going away, just dispose now.
            if (IsHandleCreated && !IsDisposed && !Disposing) BeginInvoke(popup.Dispose);
            else popup.Dispose();
        };

        var at = new Point((int)XOf(node.TimeSec) + 10, (int)YOf(node.Hz) + 10);
        _popupOpen = true;
        popup.Show(this, at);
        num.Focus();
        num.Select(0, num.Text.Length);
    }

    /// <summary>
    /// A drop-down that hands Enter, Esc and Up/Down (without modifiers) to <see cref="KeyHandler"/> before its own
    /// menu handling, so a hosted input box behaves like a normal box.
    /// </summary>
    private sealed class KeyRoutingDropDown : ToolStripDropDown
    {
        public Func<Keys, bool>? KeyHandler { get; set; }

        private bool Route(Keys keyData) =>
            (keyData & Keys.Modifiers) == Keys.None && KeyHandler?.Invoke(keyData & Keys.KeyCode) == true;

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
        if (double.TryParse(text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out hz)
            || double.TryParse(num.Text, out hz))
        {
            hz = Math.Round(Math.Clamp(hz, BeatProgram.MinHz, BeatProgram.MaxHz), 2);
            return true;
        }
        hz = 0;
        return false;
    }
}
