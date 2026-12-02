using MindStudio.Engine;
using NAudio.Wave;

namespace MindStudio.App;

/// <summary>What a live stream does when its program runs out, or when End now is pressed.</summary>
internal enum LiveEndAction
{
    /// <summary>Keep entraining at the rate the program ended on.</summary>
    Hold,
    /// <summary>Fade the pulses and tones out over the ease-out time; the music plays on clean.</summary>
    FadeOut,
    /// <summary>Fade the entrainment out, then fade the music and stop.</summary>
    Stop,
}

internal sealed class MainForm : Form
{
    private const int DefaultSampleRate = 44100;

    // State
    private Session _session = new();
    private readonly List<Song> _songs = new(); // the playlist and what probing each file found (empty = tones only)
    private PlaylistTimeline? _timeline;        // where each song sits on the joined timeline, or null for tones only
    private bool _probing;
    private CancellationTokenSource? _exportCts;
    private bool _closing;                      // the window is closing: background work must not touch the UI
    private bool _dirty;                        // the session has changes that aren't saved
    private string? _sessionPath;               // the .mindsession file this session was opened from or saved to
    private readonly AppSettings _prefs = AppSettings.Load();
    private bool _closeWhenExportEnds;          // closing was postponed until a running export has cancelled cleanly
    private bool _loadingUi;

    // Playback
    private WaveOutEvent? _output;
    private StreamPlayer? _player;
    private double _cueSec;                // where Play starts when stopped (set by Stop, seeking while stopped, the time axis)
    private double? _pendingSeekSec;       // a seek waiting for the throttle timer
    private int _swapVersion;              // newest playlist swap being prepared; older ones are dropped
    private EventHandler<StoppedEventArgs>? _onPlaybackStopped;

    // Live stream (internet radio). The link may hold a private listen key: it is never saved or logged.
    private LiveStreamReader? _live;           // the station being listened to
    private LiveSource? _liveSource;           // the buffer between the network and the sound card
    private bool _playingLive;                 // the current playback is a live stream
    private bool _liveConnecting;              // connecting or buffering before sound starts (or resumes)
    private bool _liveDry;                     // the stream's buffer ran dry: playing silence until audio returns
    private CancellationTokenSource? _liveConnectCts;
    private int _liveVersion;                  // bumps on every stop, so a connect that finishes late is dropped
    private string _liveStation = "", _liveState = "", _liveTitle = "";
    private bool _liveEnded;                   // the program has ended (its time ran out, or End now)
    private LiveEndAction _liveEndApplied;     // what was done when it ended
    private double? _liveHoldSec;              // holding the beat from here on (points after it are ignored)
    private bool _liveStopping;                // fading everything out before stopping
    private bool _liveFadedShown;              // the status already says the entrainment has faded out
    private const double LiveStopFadeSec = 3.0;

    // Controls
    private readonly ListView _songList = new()
    {
        View = View.Details, FullRowSelect = true, HideSelection = false, AllowDrop = true, MultiSelect = true,
        HeaderStyle = ColumnHeaderStyle.Nonclickable, Dock = DockStyle.Fill,
    };
    private readonly NumericUpDown _trimStart = new() { Minimum = 0, Maximum = 3600, DecimalPlaces = 1, Increment = 0.5m, Width = 64 };
    private readonly NumericUpDown _trimEnd = new() { Minimum = 0, Maximum = 3600, DecimalPlaces = 1, Increment = 0.5m, Width = 64 };
    private readonly NumericUpDown _songGain = new() { Minimum = -24, Maximum = 12, DecimalPlaces = 1, Increment = 0.5m, Width = 56 };
    private readonly Label _songEditLabel = new() { AutoSize = true, UseMnemonic = false, Padding = new Padding(0, 6, 0, 0), Text = "Selected song:" };
    private readonly System.Windows.Forms.Timer _songEditTimer = new() { Interval = 400 }; // apply trim/level edits once typing pauses
    private bool _bindingSongEdit;
    private int _dropHighlight = -1;
    private readonly NumericUpDown _crossfade = new() { Minimum = 0, Maximum = 20, DecimalPlaces = 1, Increment = 0.5m, Width = 56 };
    private readonly Label _playlistTotal = new() { AutoSize = true, UseMnemonic = false, Padding = new Padding(12, 6, 0, 0), ForeColor = SystemColors.GrayText };
    private readonly NumericUpDown _lengthMin = new() { Minimum = 1, Maximum = 180, Value = 10, Width = 60 };
    private readonly ComboBox _preset = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 220, DropDownWidth = 360, MaxDropDownItems = 24 };
    private readonly Label _presetInfo = new() { AutoSize = true, UseMnemonic = false, Padding = new Padding(8, 6, 0, 0), ForeColor = SystemColors.GrayText };
    private readonly BeatProgramEditor _editor = new() { Dock = DockStyle.Fill };
    private readonly Button _play = new() { Text = "▶ Play", AutoSize = true };
    private readonly Button _stop = new() { Text = "■ Stop", AutoSize = true, Enabled = false };
    private readonly CheckBox _bypass = new() { Text = "Hear original", AutoSize = true, Padding = new Padding(8, 5, 0, 0) };
    private readonly TrackBar _seek = new() { Minimum = 0, Maximum = 6000, TickStyle = TickStyle.None, Width = 260, SmallChange = 50, LargeChange = 300 };
    private readonly Label _time = new() { AutoSize = true, Text = "0:00 / 0:00", Padding = new Padding(0, 7, 12, 0) };
    private readonly Button _exportWav = new() { Text = "Export WAV…", AutoSize = true };
    private readonly Button _exportMp3 = new() { Text = "Export MP3…", AutoSize = true };
    private readonly ProgressBar _progress = new() { Width = 140, Height = 18, Margin = new Padding(8, 8, 8, 0) };
    private readonly Label _status = new() { AutoSize = false, AutoEllipsis = true, UseMnemonic = false, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft };
    private readonly ToolTip _statusTip = new();
    // The app's own volume, the same slider as Mind Studio's in the Windows Volume Mixer (see AppVolume).
    private readonly TrackBar _appVolumeBar = new() { Minimum = 0, Maximum = 100, TickStyle = TickStyle.None, AutoSize = false, Width = 110, SmallChange = 2, LargeChange = 10, AccessibleName = "App volume" };
    private readonly Label _appVolumeText = new() { AutoSize = true, Padding = new Padding(0, 3, 0, 0), ForeColor = SystemColors.GrayText };
    private AppVolume? _appVolume;
    private bool _settingAppVolume;            // the slider is being moved from code (following the mixer), not by hand
    private readonly CheckBox _liveOn = new() { Text = "Live stream:", AutoSize = true, Padding = new Padding(0, 5, 0, 0) };
    private readonly ComboBox _liveLink = new() { Width = 380, DropDownStyle = ComboBoxStyle.DropDown, DropDownWidth = 420 };
    private readonly Button _streamSettings = new() { Text = "Stream settings…", AutoSize = true, Visible = false };
    private readonly Label _liveLight = new() { AutoSize = true, Dock = DockStyle.Left, Visible = false, TextAlign = ContentAlignment.MiddleLeft, Padding = new Padding(0, 4, 8, 0) };
    private bool _settingLink;                 // the link box is being set from code, not typed
    private readonly ComboBox _liveEnd = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 210, Visible = false, Margin = new Padding(6, 3, 3, 3) };
    private readonly Button _endNow = new() { Text = "End now", AutoSize = true, Enabled = false, Visible = false };
    private readonly Label _lengthLabel = new() { Text = "Length without music (min):", AutoSize = true, Padding = new Padding(0, 7, 0, 0) };
    private readonly System.Windows.Forms.Timer _uiTimer = new() { Interval = 100 };
    private readonly System.Windows.Forms.Timer _seekTimer = new() { Interval = 30 }; // at most ~30 seeks a second while dragging

    private readonly EffectRow _volumeRow = new("Volume pulse",
        "Pulses the music's loudness at the beat rate. The classic and strongest method.");
    private readonly EffectRow _filterRow = new("Brightness pulse",
        "Sweeps a filter open and closed, so the tone colour pulses instead of the volume. Gentler on music.");
    private readonly EffectRow _stereoRow = new("Left-right pulse",
        "Pulses each ear in turn, half a beat apart. Best with headphones.");
    private readonly EffectRow _pitchRow = new("Pitch panning",
        "Pitch rises slightly in one ear while it falls in the other, swapping each beat: a binaural-style beat made from the music itself. Headphones needed. Works best on music that's similar in both ears.");
    private readonly CheckBox _bandOn = new() { Text = "Only pulse one frequency band (subtle, as Mind WorkStation did)", AutoSize = true, MaximumSize = new Size(380, 0), Tag = WrapTag };
    private readonly NumericUpDown _bandLow = new() { Minimum = 20, Maximum = 10000, Increment = 10, Width = 70 };
    private readonly NumericUpDown _bandHigh = new() { Minimum = 40, Maximum = 18000, Increment = 10, Width = 70 };
    private readonly CheckBox _bandSteep = new() { Text = "Steep edges", AutoSize = true, Padding = new Padding(8, 3, 0, 0) };
    private readonly ToneRow _tone1 = new("Tone layer 1");
    private readonly ToneRow _tone2 = new("Tone layer 2");
    private readonly NumericUpDown _musicGain = new() { Minimum = -24, Maximum = 6, DecimalPlaces = 1, Increment = 0.5m, Width = 64 };
    private readonly NumericUpDown _easeIn = new() { Minimum = 0, Maximum = 600, Width = 64 };
    private readonly NumericUpDown _easeOut = new() { Minimum = 0, Maximum = 600, Width = 64 };

    public MainForm()
    {
        Text = "Mind Studio";
        Width = 1240; Height = 760;
        MinimumSize = new Size(980, 620);
        StartPosition = FormStartPosition.CenterScreen;
        Font = new Font("Segoe UI", 9f);
        Icon = LoadAppIcon() ?? Icon;

        BuildLayout();
        WireEvents();

        _preset.Items.AddRange(Presets.All);
        _preset.Items.AddRange(LocalMwsPresets().ToArray());
        _preset.Items.Add("Custom");
        ApplySessionToUi();
        RefreshSongList();
        _preset.SelectedIndex = 0;
        SetStatus("Add music to the playlist (or drop files on it), or press Play to hear tones on their own.");
        RestoreWindow();
        MarkClean(null);
    }

    // ───────────────────────────── window, title, unsaved changes ─────────────────────────────

    /// <summary>Puts the window back where it was last time, if that's still on a screen.</summary>
    private void RestoreWindow()
    {
        if (_prefs.WindowWidth < MinimumSize.Width || _prefs.WindowHeight < MinimumSize.Height) return;
        var bounds = new Rectangle(_prefs.WindowX, _prefs.WindowY, _prefs.WindowWidth, _prefs.WindowHeight);
        if (!Screen.AllScreens.Any(sc => sc.WorkingArea.IntersectsWith(bounds))) return;
        StartPosition = FormStartPosition.Manual;
        Bounds = bounds;
        if (_prefs.Maximized) WindowState = FormWindowState.Maximized;
    }

    private void RememberWindow()
    {
        var b = WindowState == FormWindowState.Normal ? Bounds : RestoreBounds;
        _prefs.WindowX = b.X; _prefs.WindowY = b.Y; _prefs.WindowWidth = b.Width; _prefs.WindowHeight = b.Height;
        _prefs.Maximized = WindowState == FormWindowState.Maximized;
        _prefs.Save();
    }

    /// <summary>Something the session file would hold changed.</summary>
    private void MarkDirty()
    {
        if (_loadingUi || _dirty) return;
        _dirty = true;
        UpdateTitle();
    }

    private void MarkClean(string? path)
    {
        _sessionPath = path;
        _dirty = false;
        UpdateTitle();
    }

    private void UpdateTitle()
    {
        string name = _sessionPath != null ? Path.GetFileNameWithoutExtension(_sessionPath) : "Untitled";
        Text = $"{name}{(_dirty ? "*" : "")} – Mind Studio";
    }

    /// <summary>Before replacing or closing the session: offer to save unsaved changes. False means "don't go ahead".</summary>
    private bool ConfirmDiscardChanges(string action)
    {
        if (!_dirty) return true;
        string name = _sessionPath != null ? Path.GetFileName(_sessionPath) : "this session";
        var answer = MessageBox.Show(this, $"Save changes to {name} before {action}?", "Mind Studio",
            MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question);
        return answer switch
        {
            DialogResult.Yes => SaveSession(askForName: _sessionPath == null),
            DialogResult.No => true,
            _ => false,
        };
    }

    private void NewSession()
    {
        if (!ConfirmDiscardChanges("starting a new one")) return;
        StopPlayback();
        ReadUiIntoSession();
        var keepLive = _session.Live; // a new session stays on the same live station, if one was set
        _session = new Session { Live = keepLive };
        _songs.Clear();
        _timeline = null;
        ApplySessionToUi();
        _lengthMin.Enabled = true;
        RefreshSongList();
        _preset.SelectedIndex = 0;
        SetCue(0);
        MarkClean(null);
        SetStatus("New session. Add music, or press Play to hear tones on their own.");
    }

    /// <summary>
    /// Optional presets from a local folder of .mws sessions, which is kept out of the repo.
    /// The folder is MINDSTUDIO_MWS_DIR if set; otherwise "_private\Default Sessions" in the first parent folder of the app that has one.
    /// </summary>
    private static List<Preset> LocalMwsPresets()
    {
        try
        {
            string? dir = Environment.GetEnvironmentVariable("MINDSTUDIO_MWS_DIR");
            if (string.IsNullOrWhiteSpace(dir))
            {
                for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
                {
                    string candidate = Path.Combine(d.FullName, "_private", "Default Sessions");
                    if (Directory.Exists(candidate)) { dir = candidate; break; }
                }
            }
            return dir != null ? MwsImporter.LoadPresets(dir) : new List<Preset>();
        }
        catch (Exception) { return new List<Preset>(); }
    }

    // ───────────────────────────── layout ─────────────────────────────

    private void BuildLayout()
    {
        var newSession = new Button { Text = "New session", AutoSize = true };
        newSession.Click += (_, _) => NewSession();
        var openSession = new Button { Text = "Open session…", AutoSize = true };
        var saveSession = new Button { Text = "Save session…", AutoSize = true };
        openSession.Click += async (_, _) => await OpenSessionAsync();
        saveSession.Click += (_, _) => SaveSession(askForName: true);

        var top = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(8, 8, 8, 4), WrapContents = false };
        top.Controls.AddRange(new Control[]
        {
            _lengthLabel, _lengthMin, _liveEnd,
            new Label { Width = 24 }, newSession, openSession, saveSession,
            new Label { Width = 24 }, _liveOn, _liveLink, _streamSettings,
        });

        // Left, top: the playlist.
        var addSongs = new Button { Text = "Add…", AutoSize = true };
        var removeSongs = new Button { Text = "Remove", AutoSize = true };
        var songUp = new Button { Text = "▲ Up", AutoSize = true };
        var songDown = new Button { Text = "▼ Down", AutoSize = true };
        var clearSongs = new Button { Text = "Clear", AutoSize = true };
        addSongs.Click += async (_, _) => await AddSongsDialogAsync();
        removeSongs.Click += (_, _) => RemoveSelectedSongs();
        songUp.Click += (_, _) => MoveSelectedSongs(-1);
        songDown.Click += (_, _) => MoveSelectedSongs(+1);
        clearSongs.Click += (_, _) => ClearPlaylist();
        _songList.Columns.Add("#", 34, HorizontalAlignment.Right);
        _songList.Columns.Add("Song", 240);
        _songList.Columns.Add("Length", 70, HorizontalAlignment.Right);
        _songList.Columns.Add("Starts at", 76, HorizontalAlignment.Right);
        _songList.ClientSizeChanged += (_, _) =>
        {
            int others = _songList.Columns[0].Width + _songList.Columns[2].Width + _songList.Columns[3].Width;
            _songList.Columns[1].Width = Math.Max(80, _songList.ClientSize.Width - others - 2);
        };
        var songButtons = new FlowLayoutPanel { Dock = DockStyle.Right, FlowDirection = FlowDirection.TopDown, AutoSize = true, WrapContents = false, Padding = new Padding(6, 0, 0, 0) };
        songButtons.Controls.AddRange(new Control[] { addSongs, removeSongs, songUp, songDown, clearSongs });
        foreach (Control b in songButtons.Controls) b.MinimumSize = new Size(LogicalToDeviceUnits(84), 0);
        var songEdit = new FlowLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, WrapContents = false, Padding = new Padding(0, 4, 0, 0) };
        songEdit.Controls.AddRange(new Control[]
        {
            _songEditLabel,
            new Label { Text = "skip the first (s):", AutoSize = true, Padding = new Padding(8, 6, 0, 0) }, _trimStart,
            new Label { Text = "cut the last (s):", AutoSize = true, Padding = new Padding(8, 6, 0, 0) }, _trimEnd,
            new Label { Text = "level (dB):", AutoSize = true, Padding = new Padding(8, 6, 0, 0) }, _songGain,
        });
        var songFooter = new FlowLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, WrapContents = false, Padding = new Padding(0, 4, 0, 0) };
        songFooter.Controls.AddRange(new Control[]
        {
            new Label { Text = "Crossfade between songs (s):", AutoSize = true, Padding = new Padding(0, 6, 0, 0) }, _crossfade, _playlistTotal,
        });
        var playlistBox = new GroupBox { Text = "Music (plays in order, crossfaded; drop files here; empty = tones only)", Dock = DockStyle.Fill, Padding = new Padding(8) };
        playlistBox.Controls.Add(songFooter);
        playlistBox.Controls.Add(songEdit);
        playlistBox.Controls.Add(songButtons);
        playlistBox.Controls.Add(_songList);
        _songList.BringToFront();

        // Left: the beat program.
        var programTop = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, WrapContents = false };
        programTop.Controls.Add(new Label { Text = "Preset:", AutoSize = true, Padding = new Padding(0, 6, 0, 0) });
        programTop.Controls.Add(_preset);
        programTop.Controls.Add(_presetInfo);
        var hint = new Label
        {
            Dock = DockStyle.Bottom, AutoSize = true, ForeColor = SystemColors.GrayText, Padding = new Padding(0, 4, 0, 0),
            Text = "Click to add a point · drag to move · double-click to type Hz and time · right-click to delete · Ctrl+Z / Ctrl+Y undo, redo · wheel zooms, Shift+wheel scrolls, Home shows all · click the time axis to jump there · Space plays/pauses.",
        };
        var programBox = new GroupBox { Text = "Beat program (how fast the entrainment pulses over time)", Dock = DockStyle.Fill, Padding = new Padding(8) };
        programBox.Controls.Add(_editor);
        programBox.Controls.Add(hint);
        programBox.Controls.Add(programTop);

        // Right: what gets pulsed.
        var bandRow = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0, 0, 0, 4) };
        bandRow.Controls.AddRange(new Control[]
        {
            new Label { Text = "Band", AutoSize = true, Padding = new Padding(16, 6, 0, 0) }, _bandLow,
            new Label { Text = "to", AutoSize = true, Padding = new Padding(0, 6, 0, 0) }, _bandHigh,
            new Label { Text = "Hz", AutoSize = true, Padding = new Padding(0, 6, 0, 0) }, _bandSteep,
        });
        var bandHelp = new Label
        {
            AutoSize = true, MaximumSize = new Size(380, 0), ForeColor = SystemColors.GrayText, Margin = new Padding(16, 0, 0, 10), Tag = MainForm.WrapTag,
            Text = "Applies to the volume and left-right pulses. Everything outside the band plays untouched. 200 to 700 Hz suits nearly any music; raise the top if the track has little bass.",
        };
        var musicBox = Group("Entrain the music", _volumeRow, _bandOn, bandRow, bandHelp, _stereoRow, _pitchRow, _filterRow);
        var toneBox = Group("Optional tones (same beat program)", _tone1, _tone2);
        var mixGrid = new TableLayoutPanel { ColumnCount = 2, AutoSize = true, Dock = DockStyle.Top };
        mixGrid.Controls.Add(new Label { Text = "Music level (dB)", AutoSize = true, Padding = new Padding(0, 5, 0, 0) }, 0, 0);
        mixGrid.Controls.Add(_musicGain, 1, 0);
        mixGrid.Controls.Add(new Label { Text = "Ease in over (seconds)", AutoSize = true, Padding = new Padding(0, 5, 0, 0) }, 0, 1);
        mixGrid.Controls.Add(_easeIn, 1, 1);
        mixGrid.Controls.Add(new Label { Text = "Ease out over (seconds)", AutoSize = true, Padding = new Padding(0, 5, 0, 0) }, 0, 2);
        mixGrid.Controls.Add(_easeOut, 1, 2);
        var mixBox = Group("Mix", mixGrid);

        var right = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoScroll = true, Padding = new Padding(4, 0, 4, 0),
        };
        right.Controls.AddRange(new Control[] { musicBox, toneBox, mixBox });
        // Keep every group, and every description inside it, as wide as the panel, so text wraps instead of running off.
        void FitRight()
        {
            int w = right.ClientSize.Width - 12 - (right.VerticalScroll.Visible ? SystemInformation.VerticalScrollBarWidth : 0);
            w = Math.Max(LogicalToDeviceUnits(240), w);
            right.SuspendLayout();
            foreach (Control c in right.Controls)
            {
                var size = new Size(w, 0); // height 0 = no limit
                c.MinimumSize = size;
                c.MaximumSize = size;
                FitWrapLabels(c, w - LogicalToDeviceUnits(28));
            }
            right.ResumeLayout(true);
        }
        right.SizeChanged += (_, _) => FitRight();
        Shown += (_, _) => FitRight();
        DpiChanged += (_, _) => FitRight();

        var middle = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, Padding = new Padding(8, 0, 8, 0) };
        middle.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        // Both sides grow with the window: the settings take about 40%, but never less than their fixed-width
        // rows (sliders, band boxes) need, so nothing gets cut off when the window is small.
        middle.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        middle.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 440));
        middle.SizeChanged += (_, _) =>
        {
            float want = Math.Max(LogicalToDeviceUnits(440), middle.ClientSize.Width * 0.4f);
            if (Math.Abs(middle.ColumnStyles[1].Width - want) > 1) middle.ColumnStyles[1].Width = want;
        };
        var left = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2, Margin = Padding.Empty };
        left.RowStyles.Add(new RowStyle(SizeType.Absolute, LogicalToDeviceUnits(222)));
        left.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        left.Controls.Add(playlistBox, 0, 0);
        left.Controls.Add(programBox, 0, 1);
        middle.Controls.Add(left, 0, 0);
        middle.Controls.Add(right, 1, 0);

        var bottom = new FlowLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, Padding = new Padding(8, 6, 8, 8), WrapContents = false };
        _liveEnd.Items.AddRange(new object[] { "then hold the last beat", "then fade out the entrainment", "then stop playback" });
        _liveEnd.SelectedIndex = Enum.TryParse<LiveEndAction>(_prefs.LiveEndAction, out var endAction) ? (int)endAction : 0;
        bottom.Controls.AddRange(new Control[] { _play, _stop, _endNow, _bypass, _seek, _time, _exportWav, _exportMp3, _progress });
        // The status gets a row of its own, so long messages (station, song, program state) aren't cut off.
        var statusRow = new Panel { Dock = DockStyle.Bottom, Height = LogicalToDeviceUnits(30), Padding = new Padding(12, 0, 12, 4) };
        statusRow.Controls.Add(_status);
        // The app volume sits at the right end of the status row, like a volume control on a status bar.
        _appVolumeBar.Height = LogicalToDeviceUnits(24);
        var volumeBox = new FlowLayoutPanel { Dock = DockStyle.Right, AutoSize = true, WrapContents = false, Margin = Padding.Empty, Padding = new Padding(8, 0, 0, 0) };
        volumeBox.Controls.AddRange(new Control[] { new Label { Text = "Volume", AutoSize = true, Padding = new Padding(0, 3, 0, 0) }, _appVolumeBar, _appVolumeText });
        statusRow.Controls.Add(volumeBox);
        statusRow.Controls.Add(_liveLight); // docked left of the status text
        _liveLight.Font = new Font(Font, FontStyle.Bold);
        // A grey hint inside the empty link box (Windows' "cue banner").
        _liveLink.HandleCreated += (_, _) => SendMessage(_liveLink.Handle, 0x1703 /* CB_SETCUEBANNER */, IntPtr.Zero,
            "Paste a .pls or stream link (Shoutcast / Icecast MP3, e.g. DI.FM)");
        RefreshRecentStations();

        Controls.Add(middle);
        Controls.Add(bottom);
        Controls.Add(statusRow);
        Controls.Add(top);
    }

    /// <summary>Marks a label or check box whose text should wrap to the width of the settings panel.</summary>
    internal const string WrapTag = "wrap";

    private static void FitWrapLabels(Control parent, int width)
    {
        foreach (Control c in parent.Controls)
        {
            if (Equals(c.Tag, WrapTag))
            {
                // Account for how far in the label sits (indent margins), so its right edge stays inside the panel.
                int w = Math.Max(120, width - c.Margin.Left);
                c.MaximumSize = new Size(w, 0);
            }
            if (c.HasChildren) FitWrapLabels(c, width);
        }
    }

    private static GroupBox Group(string title, params Control[] rows)
    {
        var box = new GroupBox { Text = title, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Padding = new Padding(8) };
        var stack = new FlowLayoutPanel { Dock = DockStyle.Top, FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoSize = true };
        foreach (var r in rows) stack.Controls.Add(r);
        box.Controls.Add(stack);
        return box;
    }

    // ───────────────────────────── events ─────────────────────────────

    /// <summary>Ctrl+Z undoes and Ctrl+Y / Ctrl+Shift+Z redoes beat-program edits, wherever focus is,
    /// except in text and number boxes, which keep their own undo.</summary>
    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        bool undo = keyData == (Keys.Control | Keys.Z);
        bool redo = keyData == (Keys.Control | Keys.Y) || keyData == (Keys.Control | Keys.Shift | Keys.Z);
        if ((undo || redo) && !FocusIsTextEntry() && !_editor.IsEditing)
        {
            if (undo) _editor.Undo(); else _editor.Redo();
            return true;
        }
        if (keyData == Keys.Space && !FocusIsTextEntry() && !_editor.IsEditing && _play.Enabled)
        {
            TogglePlay();
            return true;
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    private bool FocusIsTextEntry()
    {
        Control? c = ActiveControl;
        while (c is ContainerControl cc && cc.ActiveControl != null) c = cc.ActiveControl;
        for (; c != null; c = c.Parent)
            if (c is TextBoxBase || c is UpDownBase || c is ComboBox { DropDownStyle: not ComboBoxStyle.DropDownList })
                return true;
        return false;
    }

    private void WireEvents()
    {
        _preset.SelectedIndexChanged += (_, _) =>
        {
            if (_loadingUi) return;
            if (_preset.SelectedItem is Preset p)
            {
                _session.Program = p.ToProgram(CurrentLength());
                _editor.Program = _session.Program;
                _presetInfo.Text = p.Description;
                SettingsChanged();
            }
            else _presetInfo.Text = "Your own shape.";
        };
        _editor.ProgramChanged += (_, _) =>
        {
            SetPresetSilently(_preset.Items.Count - 1); // "Custom"
            _presetInfo.Text = "Your own shape.";
            SettingsChanged();
        };
        _lengthMin.ValueChanged += (_, _) =>
        {
            if (_loadingUi || (_songs.Count > 0 && !_liveOn.Checked)) return;
            double old = _session.LengthSec;
            _session.LengthSec = (double)_lengthMin.Value * 60;
            _editor.Rescale(old, _session.LengthSec); // stretches the points and the undo history together, live too
            SettingsChanged();
        };
        _crossfade.ValueChanged += (_, _) =>
        {
            if (_loadingUi) return;
            _session.Playlist.CrossfadeSec = (double)_crossfade.Value;
            PlaylistChanged();
        };
        // Dragging: files from Explorer are added; rows dragged within the list are moved to where they're dropped.
        _songList.ItemDrag += (_, _) =>
        {
            if (_songList.SelectedIndices.Count == 0 || _probing) return;
            _songList.DoDragDrop(new SongMove(_songList.SelectedIndices.Cast<int>().OrderBy(i => i).ToArray()), DragDropEffects.Move);
            SetDropHighlight(-1);
        };
        _songList.DragEnter += (_, e) => e.Effect = DropEffect(e);
        _songList.DragOver += (_, e) =>
        {
            e.Effect = DropEffect(e);
            if (e.Data?.GetDataPresent(typeof(SongMove)) == true) SetDropHighlight(DropIndex(e.X, e.Y));
        };
        _songList.DragLeave += (_, _) => SetDropHighlight(-1);
        _songList.DragDrop += async (_, e) =>
        {
            SetDropHighlight(-1);
            if (e.Data?.GetData(typeof(SongMove)) is SongMove move) MoveSongsTo(move.Indices, DropIndex(e.X, e.Y));
            else if (e.Data?.GetData(DataFormats.FileDrop) is string[] files) await AddSongsAsync(files);
        };
        _songList.SelectedIndexChanged += (_, _) => BindSongEditor();
        foreach (var num in new[] { _trimStart, _trimEnd, _songGain })
            num.ValueChanged += (_, _) =>
            {
                if (_bindingSongEdit || _songList.SelectedIndices.Count != 1) return;
                var e = _songs[_songList.SelectedIndices[0]].Entry;
                e.TrimStartSec = (double)_trimStart.Value;
                e.TrimEndSec = (double)_trimEnd.Value;
                e.GainDb = (double)_songGain.Value;
                _songEditTimer.Stop();
                _songEditTimer.Start();
            };
        _songEditTimer.Tick += (_, _) =>
        {
            _songEditTimer.Stop();
            int keep = _songList.SelectedIndices.Count == 1 ? _songList.SelectedIndices[0] : -1;
            PlaylistChanged();
            if (keep >= 0 && keep < _songList.Items.Count) _songList.Items[keep].Selected = true;
            SetStatus("Song updated. The beat program was stretched to the new length.");
        };
        _songList.KeyDown += (_, e) => { if (e.KeyCode == Keys.Delete) { RemoveSelectedSongs(); e.Handled = true; } };

        foreach (var row in new Control[] { _volumeRow, _filterRow, _stereoRow, _pitchRow, _tone1, _tone2 })
            ((IChangeNotifier)row).Changed += (_, _) => { if (!_loadingUi) { ReadUiIntoSession(); SettingsChanged(); } };
        foreach (var num in new[] { _musicGain, _easeIn, _easeOut, _bandLow, _bandHigh })
            num.ValueChanged += (_, _) => { if (!_loadingUi) { ReadUiIntoSession(); SettingsChanged(); } };
        foreach (var box in new[] { _bandOn, _bandSteep })
            box.CheckedChanged += (_, _) =>
            {
                _bandLow.Enabled = _bandHigh.Enabled = _bandSteep.Enabled = _bandOn.Checked;
                if (!_loadingUi) { ReadUiIntoSession(); SettingsChanged(); }
            };

        _play.Click += (_, _) => TogglePlay();
        _liveOn.CheckedChanged += (_, _) => LiveModeChanged();
        _endNow.Click += (_, _) => EndLiveNow();
        _liveEnd.SelectedIndexChanged += (_, _) =>
        {
            _prefs.LiveEndAction = SelectedLiveEnd.ToString();
            if (!_loadingUi) MarkDirty();
            // Already ended, and now asked for a stronger ending (hold < fade out < stop): do it now.
            if (_playingLive && _liveEnded && SelectedLiveEnd > _liveEndApplied)
                ApplyLiveEnd(SelectedLiveEnd, LivePositionSec());
        };
        _liveLink.TextChanged += (_, _) => OnLiveLinkChanged();
        _streamSettings.Click += (_, _) => OpenStreamSettings();
        _stop.Click += (_, _) => { StopPlayback(); SetCue(0); };
        _bypass.CheckedChanged += (_, _) => { if (_player != null) _player.Bypass = _bypass.Checked; };
        _seek.Scroll += (_, _) => RequestSeek(_seek.Value / 10.0); // the bar counts tenths of a second
        _editor.SeekRequested += (_, sec) => RequestSeek(sec);
        _seekTimer.Tick += (_, _) => ApplyPendingSeek();
        _exportWav.Click += async (_, _) => await ExportAsync(mp3: false);
        _exportMp3.Click += async (_, _) => await ExportAsync(mp3: true);

        _appVolume = new AppVolume();
        _appVolume.Changed += (_, _) => ShowAppVolume();
        _appVolumeBar.ValueChanged += (_, _) =>
        {
            if (_settingAppVolume || _appVolume == null) return;
            _appVolume.Volume = _appVolumeBar.Value / 100f;
            ShowAppVolume();
        };
        ShowAppVolume();
        _statusTip.SetToolTip(_appVolumeBar,
            "How loud Mind Studio plays, without touching your computer's main volume. It's the same slider as " +
            "Mind Studio's in the Windows Volume Mixer, so moving either one moves both. Exported files aren't affected.");

        _uiTimer.Tick += (_, _) => UpdatePlaybackUi();
        _uiTimer.Start(); // also keeps the seek bar's range and the cue up to date while stopped
        FormClosing += (_, e) =>
        {
            if (!_closeWhenExportEnds && !ConfirmDiscardChanges("closing"))
            {
                e.Cancel = true;
                return;
            }
            if (!_closing) RememberWindow();
            _closing = true;
            if (_exportCts != null)
            {
                // Let the export stop and delete its half-written file, then close.
                e.Cancel = true;
                _closeWhenExportEnds = true;
                _exportCts.Cancel();
                SetStatus("Cancelling the export before closing…");
                return;
            }
            StopPlayback(); // unhooks, stops and disposes the audio output and the decoders before the window goes
            _uiTimer.Stop();
            _seekTimer.Stop();
        };
        FormClosed += (_, _) => { _appVolume?.Dispose(); _appVolume = null; _uiTimer.Dispose(); _seekTimer.Dispose(); _songEditTimer.Dispose(); _statusTip.Dispose(); };
    }

    /// <summary>Moves the app volume slider and its label to match Windows (after a change from either side).</summary>
    private void ShowAppVolume()
    {
        if (_appVolume is not { Available: true } v)
        {
            _appVolumeBar.Enabled = false;
            _appVolumeText.Text = "–";
            return;
        }
        _appVolumeBar.Enabled = true;
        int pct = (int)Math.Round(v.Volume * 100);
        // Leave the slider alone while it's being dragged; it already shows what the hand is doing.
        if (!_appVolumeBar.Capture && _appVolumeBar.Value != pct)
        {
            _settingAppVolume = true;
            try { _appVolumeBar.Value = Math.Clamp(pct, 0, 100); }
            finally { _settingAppVolume = false; }
        }
        _appVolumeText.Text = v.Muted ? "Muted" : $"{pct}%";
    }

    /// <summary>While playing, hand the new settings and beat program to the stream: they're heard within a block.</summary>
    private void SettingsChanged()
    {
        MarkDirty();
        if (_player != null)
        {
            _player.Update(ProgramForPlayer(), _session.Settings);
            if (_playingLive) ShowLiveStatus(); else SetStatus("Updated.");
        }
        else SetStatus("Settings changed. Press Play to hear them.");
    }

    // ───────────────────────────── session <-> UI ─────────────────────────────

    /// <summary>The beat program's timeline: the playlist's length, or the set length for tones only and live streams.</summary>
    private double CurrentLength() => !_liveOn.Checked && _timeline != null ? (double)_timeline.TotalFrames / _timeline.SampleRate : _session.LengthSec;

    private void ApplySessionToUi()
    {
        _loadingUi = true;
        try
        {
            var s = _session.Settings;
            _volumeRow.Set(s.VolumePulse);
            _filterRow.Set(s.FilterPulse);
            _stereoRow.Set(s.StereoPulse);
            _pitchRow.Set(s.PitchPan);
            _bandOn.Checked = s.Band.Enabled;
            _bandLow.Value = (decimal)Math.Clamp(s.Band.LowHz, 20, 10000);
            _bandHigh.Value = (decimal)Math.Clamp(s.Band.HighHz, 40, 18000);
            _bandSteep.Checked = s.Band.Steep;
            _bandLow.Enabled = _bandHigh.Enabled = _bandSteep.Enabled = _bandOn.Checked;
            while (s.Tones.Count < 2) s.Tones.Add(new ToneLayer());
            _tone1.Set(s.Tones[0]);
            _tone2.Set(s.Tones[1]);
            _musicGain.Value = (decimal)Math.Clamp(s.MusicGainDb, -24, 6);
            _easeIn.Value = (decimal)Math.Clamp(s.EaseInSec, 0, 600);
            _easeOut.Value = (decimal)Math.Clamp(s.EaseOutSec, 0, 600);
            _lengthMin.Value = (decimal)Math.Clamp(Math.Round(_session.LengthSec / 60), 1, 180);
            _crossfade.Value = (decimal)Math.Clamp(_session.Playlist.CrossfadeSec, 0, 20);
            var live = _session.Live;
            _liveOn.Checked = live != null;
            if (live != null)
            {
                var recent = _prefs.RecentStations.FirstOrDefault(r => r.Link == live.Link);
                SetLinkText(recent?.Name ?? live.Link);
                if (Enum.TryParse<LiveEndAction>(live.EndAction, out var end)) _liveEnd.SelectedIndex = (int)end;
            }
            _editor.LengthSec = CurrentLength();
            _editor.Program = _session.Program;
        }
        finally { _loadingUi = false; }
    }

    private void ReadUiIntoSession()
    {
        var s = _session.Settings;
        _volumeRow.Get(s.VolumePulse);
        _filterRow.Get(s.FilterPulse);
        _stereoRow.Get(s.StereoPulse);
        _pitchRow.Get(s.PitchPan);
        s.Band.Enabled = _bandOn.Checked;
        s.Band.LowHz = (double)_bandLow.Value;
        s.Band.HighHz = Math.Max((double)_bandHigh.Value, s.Band.LowHz + 10);
        s.Band.Steep = _bandSteep.Checked;
        _tone1.Get(s.Tones[0]);
        _tone2.Get(s.Tones[1]);
        s.MusicGainDb = (double)_musicGain.Value;
        s.EaseInSec = (double)_easeIn.Value;
        s.EaseOutSec = (double)_easeOut.Value;
        _session.Live = _liveOn.Checked
            ? new LiveStreamSource { Link = LiveTemplate(out string? name), Name = name, EndAction = SelectedLiveEnd.ToString() }
            : null;
    }

    private void SetPresetSilently(int index)
    {
        _loadingUi = true;
        try { _preset.SelectedIndex = index; } finally { _loadingUi = false; }
    }

    // ───────────────────────────── files ─────────────────────────────

    private async Task AddSongsDialogAsync()
    {
        using var dlg = new OpenFileDialog
        {
            Filter = AudioIO.OpenFilter, Title = "Add music or soundscapes", Multiselect = true,
            InitialDirectory = AppSettings.Existing(_prefs.MusicFolder) ?? "",
        };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        _prefs.MusicFolder = Path.GetDirectoryName(dlg.FileNames[0]);
        await AddSongsAsync(dlg.FileNames);
    }

    /// <summary>Probes the files in the background and adds the readable ones to the end of the playlist.</summary>
    private async Task AddSongsAsync(IEnumerable<string> paths)
    {
        if (_probing) return;
        var entries = paths.Where(File.Exists).Select(p => new PlaylistEntry { Path = Path.GetFullPath(p) }).ToList();
        if (entries.Count == 0) return;
        var (songs, problems) = await ProbeAsync(entries);
        if (_closing || IsDisposed) return;
        if (songs.Count > 0)
        {
            _songs.AddRange(songs);
            PlaylistChanged();
            SetStatus(songs.Count == 1 ? $"Added {songs[0].Title}. The beat program was stretched to fit." : $"Added {songs.Count} songs. The beat program was stretched to fit.");
        }
        ReportSkipped(problems);
    }

    /// <summary>Reads each file's length and sample rate off the UI thread, with progress. Unreadable files are listed, not added.</summary>
    private async Task<(List<Song> Songs, List<string> Problems)> ProbeAsync(IReadOnlyList<PlaylistEntry> entries)
    {
        var songs = new List<Song>();
        var problems = new List<string>();
        _probing = true;
        SetBusy(true);
        try
        {
            for (int i = 0; i < entries.Count; i++)
            {
                if (_closing) break;
                var e = entries[i];
                SetStatus($"Reading {i + 1} of {entries.Count}: {Path.GetFileName(e.Path)}…");
                _progress.Value = (int)(100.0 * i / entries.Count);
                try
                {
                    var info = await Task.Run(() => AudioIO.Probe(e.Path));
                    if (info.DurationSec < 0.5) problems.Add($"{Path.GetFileName(e.Path)}: too short.");
                    else songs.Add(new Song(e, info));
                }
                catch (Exception ex)
                {
                    problems.Add($"{Path.GetFileName(e.Path)}: {ex.Message}");
                }
            }
        }
        finally
        {
            _probing = false;
            if (!_closing && !IsDisposed) SetBusy(false);
        }
        return (songs, problems);
    }

    private void ReportSkipped(List<string> problems)
    {
        if (problems.Count == 0) return;
        MessageBox.Show(this,
            "These files couldn't be read and were left out. Windows may not have a decoder for them, or they may be copy-protected; MP3, WAV and FLAC always work.\n\n• "
            + string.Join("\n• ", problems),
            "Some files were skipped", MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    private void RemoveSelectedSongs()
    {
        var idx = _songList.SelectedIndices.Cast<int>().OrderByDescending(i => i).ToList();
        if (idx.Count == 0) return;
        foreach (int i in idx) _songs.RemoveAt(i);
        PlaylistChanged();
        SetStatus(_songs.Count == 0 ? "Playlist empty: tones only." : "Removed. The beat program was stretched to fit.");
    }

    /// <summary>Moves the selected songs up or down one place, keeping them selected.</summary>
    private void MoveSelectedSongs(int dir)
    {
        var idx = _songList.SelectedIndices.Cast<int>().OrderBy(i => i).ToList();
        if (idx.Count == 0) return;
        if (dir < 0 && idx[0] == 0 || dir > 0 && idx[^1] == _songs.Count - 1) return;
        var selected = new HashSet<Song>(idx.Select(i => _songs[i]));
        foreach (int i in dir < 0 ? idx : Enumerable.Reverse(idx))
        {
            (_songs[i], _songs[i + dir]) = (_songs[i + dir], _songs[i]);
        }
        PlaylistChanged();
        for (int i = 0; i < _songs.Count; i++) _songList.Items[i].Selected = selected.Contains(_songs[i]);
    }

    private void ClearPlaylist()
    {
        if (_songs.Count == 0) return;
        _songs.Clear();
        PlaylistChanged();
        SetStatus("Tones only. Switch on a tone layer on the right, then Play.");
    }

    /// <summary>
    /// After any playlist edit: rebuild the timeline, stretch the beat program (and its undo history) to the new
    /// length, refresh the list and markers, and if playing, carry on from the same moment with the new playlist.
    /// </summary>
    private void PlaylistChanged(bool stretch = true)
    {
        MarkDirty();
        double old = CurrentLength();
        double? playingAt = _player != null ? (double)_player.PositionFrames / _player.WaveFormat.SampleRate : null;

        _session.Playlist.Entries = _songs.Select(s => s.Entry).ToList();
        _timeline = _songs.Count > 0 ? AudioIO.Timeline(_songs, _session.Playlist.CrossfadeSec) : null;
        double now = CurrentLength();
        if (stretch) _editor.Rescale(old, now); else _editor.LengthSec = now;
        _lengthMin.Enabled = _songs.Count == 0 || _liveOn.Checked;
        RefreshSongList();

        if (playingAt is { } t) { if (!_playingLive) SwapPlaylistWhilePlaying(Math.Min(t, Math.Max(0, now - 1))); }
        else SetCue(Math.Min(_cueSec, now));
    }

    /// <summary>Rows being dragged within the list.</summary>
    private sealed record SongMove(int[] Indices);

    private DragDropEffects DropEffect(DragEventArgs e)
    {
        if (_probing) return DragDropEffects.None;
        if (e.Data?.GetDataPresent(typeof(SongMove)) == true) return DragDropEffects.Move;
        return e.Data?.GetDataPresent(DataFormats.FileDrop) == true ? DragDropEffects.Copy : DragDropEffects.None;
    }

    /// <summary>Where a drop at screen point (x, y) goes: before the row under it, or after it if over its lower half.</summary>
    private int DropIndex(int x, int y)
    {
        var pt = _songList.PointToClient(new Point(x, y));
        var item = _songList.GetItemAt(Math.Max(2, pt.X), pt.Y);
        if (item == null) return pt.Y < 0 ? 0 : _songs.Count;
        return pt.Y > item.Bounds.Top + item.Bounds.Height / 2 ? item.Index + 1 : item.Index;
    }

    /// <summary>Shades the row a drop will land in front of (the list has no insertion line in this view).</summary>
    private void SetDropHighlight(int index)
    {
        if (index == _dropHighlight) return;
        if (_dropHighlight >= 0 && _dropHighlight < _songList.Items.Count) _songList.Items[_dropHighlight].BackColor = _songList.BackColor;
        _dropHighlight = index;
        if (index >= 0 && index < _songList.Items.Count) _songList.Items[index].BackColor = SystemColors.GradientInactiveCaption;
    }

    /// <summary>Moves the given rows (in order) so they land before position <paramref name="target"/>.</summary>
    private void MoveSongsTo(int[] indices, int target)
    {
        var moving = indices.Where(i => i >= 0 && i < _songs.Count).Select(i => _songs[i]).ToList();
        if (moving.Count == 0) return;
        int before = indices.Count(i => i < target); // rows above the target that leave
        foreach (var song in moving) _songs.Remove(song);
        int at = Math.Clamp(target - before, 0, _songs.Count);
        _songs.InsertRange(at, moving);
        if (indices.SequenceEqual(Enumerable.Range(at, moving.Count))) return; // dropped where they already were
        PlaylistChanged();
        for (int i = 0; i < _songs.Count; i++) _songList.Items[i].Selected = moving.Contains(_songs[i]);
        SetStatus("Moved. The beat program keeps its shape.");
    }

    /// <summary>Shows the selected song's trim and level (only when exactly one song is selected).</summary>
    private void BindSongEditor()
    {
        bool one = _songList.SelectedIndices.Count == 1;
        _trimStart.Enabled = _trimEnd.Enabled = _songGain.Enabled = one;
        _bindingSongEdit = true;
        try
        {
            if (one)
            {
                var song = _songs[_songList.SelectedIndices[0]];
                decimal len = (decimal)Math.Max(1, song.Info.DurationSec);
                _trimStart.Maximum = _trimEnd.Maximum = Math.Max(0, len - 1);
                _trimStart.Value = Math.Clamp((decimal)song.Entry.TrimStartSec, 0, _trimStart.Maximum);
                _trimEnd.Value = Math.Clamp((decimal)song.Entry.TrimEndSec, 0, _trimEnd.Maximum);
                _songGain.Value = Math.Clamp((decimal)song.Entry.GainDb, _songGain.Minimum, _songGain.Maximum);
                _songEditLabel.Text = $"{song.Title}:";
            }
            else _songEditLabel.Text = _songList.SelectedIndices.Count > 1 ? "Select one song to trim it:" : "Selected song:";
        }
        finally { _bindingSongEdit = false; }
    }

    /// <summary>Redraws the song list, the total and the graph markers from the current timeline.</summary>
    private void RefreshSongList()
    {
        _songList.BeginUpdate();
        try
        {
            _songList.Items.Clear();
            for (int i = 0; i < _songs.Count; i++)
            {
                double rate = _timeline!.SampleRate;
                var item = new ListViewItem((i + 1).ToString());
                item.SubItems.Add(_songs[i].Title);
                item.SubItems.Add(FormatTime(_timeline.Lengths[i] / rate));
                item.SubItems.Add(FormatTime(_timeline.Starts[i] / rate));
                item.ToolTipText = $"{_songs[i].Entry.Path}\n{_songs[i].Info.SampleRate} Hz";
                _songList.Items.Add(item);
            }
        }
        finally { _songList.EndUpdate(); }
        _songList.ShowItemToolTips = true;
        _dropHighlight = -1;
        BindSongEditor();

        if (_timeline == null)
        {
            _playlistTotal.Text = "No music: tones only, for the length set above.";
            _editor.SongMarkers = Array.Empty<(double, string)>();
        }
        else
        {
            double rate = _timeline.SampleRate;
            string resample = _songs.Any(s => s.Info.SampleRate != _timeline.SampleRate) ? $" · resampled to {_timeline.SampleRate} Hz" : "";
            _playlistTotal.Text = $"{_songs.Count} song{(_songs.Count == 1 ? "" : "s")} · total {FormatTime(_timeline.TotalFrames / rate)}{resample}";
            _editor.SongMarkers = _songs.Select((s, i) => (_timeline.Starts[i] / rate, s.Title)).ToList();
        }
    }

    private async Task OpenSessionAsync()
    {
        if (!ConfirmDiscardChanges("opening another session")) return;
        using var dlg = new OpenFileDialog
        {
            Filter = "Sessions (*.mindsession, *.mws)|*.mindsession;*.mws|Mind Studio session|*.mindsession|Mind WorkStation session|*.mws|All files|*.*",
            InitialDirectory = AppSettings.Existing(_prefs.SessionFolder) ?? "",
        };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        _prefs.SessionFolder = Path.GetDirectoryName(dlg.FileName);
        if (string.Equals(Path.GetExtension(dlg.FileName), ".mws", StringComparison.OrdinalIgnoreCase))
        {
            OpenMwsSession(dlg.FileName);
            return;
        }
        Session loaded;
        try { loaded = Session.Load(dlg.FileName); }
        catch (Exception ex) { ShowError($"Couldn't open that session.\n\n{ex.Message}"); return; }

        StopPlayback();
        // Songs that moved: ask where they are now; skip any the user can't find.
        var notFound = new List<string>();
        foreach (var e in loaded.Playlist.Entries.ToList())
        {
            if (File.Exists(e.Path)) continue;
            string name = Path.GetFileName(e.Path);
            using var locate = new OpenFileDialog
            {
                Filter = AudioIO.OpenFilter, Title = $"Locate “{name}”", FileName = name,
                InitialDirectory = AppSettings.Existing(_prefs.MusicFolder) ?? "",
            };
            if (locate.ShowDialog(this) == DialogResult.OK) e.Path = locate.FileName;
            else { loaded.Playlist.Entries.Remove(e); notFound.Add($"{name}: not found."); }
        }

        var (songs, problems) = await ProbeAsync(loaded.Playlist.Entries);
        if (_closing || IsDisposed) return;
        _session = loaded;
        _songs.Clear();
        _songs.AddRange(songs);
        _session.Playlist.Entries = songs.Select(s => s.Entry).ToList();
        _timeline = songs.Count > 0 ? AudioIO.Timeline(songs, _session.Playlist.CrossfadeSec) : null;
        ApplySessionToUi(); // the saved beat program is used as it is, not stretched
        _lengthMin.Enabled = _songs.Count == 0 || _liveOn.Checked;
        RefreshSongList();
        SetPresetSilently(_preset.Items.Count - 1);
        _presetInfo.Text = "Loaded from session file.";
        SetCue(0);
        MarkClean(dlg.FileName);
        SetStatus($"Opened {Path.GetFileName(dlg.FileName)}.");
        ReportSkipped(notFound.Concat(problems).ToList());
    }

    /// <summary>
    /// Imports a Mind WorkStation session. MWS sessions carry no music of their own (their sound beds were MWS files),
    /// so the playlist already open stays open and the program is stretched to fit it, the same way presets are.
    /// </summary>
    private void OpenMwsSession(string path)
    {
        MwsImportResult result;
        try { result = MwsImporter.Load(path); }
        catch (Exception ex) { ShowError($"Couldn't read that Mind WorkStation session.\n\n{ex.Message}"); return; }

        StopPlayback();
        ReadUiIntoSession();
        var imported = result.Session;
        bool hasMusic = _songs.Count > 0 && !_liveOn.Checked;
        if (hasMusic) imported.Program.Rescale(result.OriginalLengthSec, CurrentLength());
        if (_songs.Count > 0) imported.Playlist = _session.Playlist;
        imported.Live = _session.Live; // stays on the live station, if one was set
        _session = imported;
        ApplySessionToUi();
        _lengthMin.Enabled = !hasMusic;
        SetCue(0);
        _sessionPath = null;
        _dirty = false;
        MarkDirty(); // an import is a new session that hasn't been saved yet
        RefreshSongList();
        SetPresetSilently(_preset.Items.Count - 1);
        _presetInfo.Text = $"From Mind WorkStation: {result.Title}";

        string lengthNote = hasMusic
            ? $"Its {result.OriginalLengthSec / 60:0.#}-minute program was stretched to fit your music."
            : $"It runs {result.OriginalLengthSec / 60:0.#} minutes as tones only. Add music to entrain it.";
        SetStatus($"Imported {Path.GetFileName(path)}. {lengthNote}");

        var text = new System.Text.StringBuilder();
        if (result.Description.Length > 0) text.AppendLine(result.Description).AppendLine();
        text.AppendLine(lengthNote);
        if (result.Notes.Count > 0)
        {
            text.AppendLine().AppendLine("What was carried over differently:");
            foreach (var n in result.Notes) text.AppendLine("• " + n);
        }
        MessageBox.Show(this, text.ToString().Trim(), $"Imported: {result.Title}", MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    /// <summary>Saves the session. True if it was saved (false if cancelled or it failed).</summary>
    private bool SaveSession(bool askForName)
    {
        ReadUiIntoSession();
        string? path = askForName ? null : _sessionPath;
        if (path == null)
        {
            using var dlg = new SaveFileDialog
            {
                Filter = "Mind Studio session|*.mindsession",
                FileName = _sessionPath != null ? Path.GetFileName(_sessionPath) : SuggestedName() + ".mindsession",
                InitialDirectory = AppSettings.Existing(_sessionPath != null ? Path.GetDirectoryName(_sessionPath) : _prefs.SessionFolder) ?? "",
            };
            if (dlg.ShowDialog(this) != DialogResult.OK) return false;
            path = dlg.FileName;
            _prefs.SessionFolder = Path.GetDirectoryName(path);
        }
        try
        {
            _session.Save(path);
            MarkClean(path);
            SetStatus($"Saved {Path.GetFileName(path)}.");
            return true;
        }
        catch (Exception ex)
        {
            ShowError($"Couldn't save the session.\n\n{ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// A file name for exports and saves: "first song (+ N more) - preset". The preset part used to be the first word
    /// of the preset's name, which for the "MWS: …" presets was "mws:", hence a colon in the name; now the whole
    /// name is used (without the "MWS: " prefix), and the result is made safe for Windows.
    /// </summary>
    private string SuggestedName()
    {
        string baseName = _songs.Count > 0 ? _songs[0].Title + (_songs.Count > 1 ? $" + {_songs.Count - 1} more" : "") : "Tones";
        string preset = _preset.SelectedItem is Preset p
            ? (p.Name.StartsWith("MWS: ", StringComparison.Ordinal) ? p.Name[5..] : p.Name)
            : "Custom";
        return SafeFileName($"{baseName} - {preset}");
    }

    /// <summary>
    /// Makes text usable as a Windows file name: characters Windows doesn't allow (\ / : * ? " &lt; &gt; | and control
    /// characters) become "-", runs of spaces collapse, trailing dots and spaces go, and it's kept to 100 characters.
    /// </summary>
    internal static string SafeFileName(string name)
    {
        var bad = new HashSet<char>(Path.GetInvalidFileNameChars()) { ':' };
        var sb = new System.Text.StringBuilder(name.Length);
        foreach (char c in name) sb.Append(bad.Contains(c) || char.IsControl(c) ? '-' : c);
        string s = System.Text.RegularExpressions.Regex.Replace(sb.ToString(), @"\s+", " ").Trim();
        if (s.Length > 100) s = s[..100];
        s = s.TrimEnd('.', ' ', '-').TrimStart(' ');
        return s.Length == 0 ? "Mind Studio export" : s;
    }

    /// <summary>The window icon, from the copy of Foxwave.ico embedded in the program (all its sizes).</summary>
    private static Icon? LoadAppIcon()
    {
        try
        {
            using var stream = typeof(MainForm).Assembly.GetManifestResourceStream("Foxwave.ico");
            return stream != null ? new Icon(stream) : null;
        }
        catch (Exception) { return null; } // a missing or bad icon is no reason not to start
    }

    // ───────────────────────────── render, play, export ─────────────────────────────

    /// <summary>
    /// A recipe for a fresh source for the current session: the playlist decoded and joined on the fly, or silence for
    /// tones only. It captures a snapshot, so it can be opened on another thread while the playlist is edited.
    /// </summary>
    private Func<IStereoSource> SourceFactory()
    {
        if (_songs.Count == 0)
        {
            double len = _session.LengthSec;
            return () => new SilenceSource(len, DefaultSampleRate);
        }
        var songs = _songs.ToList();
        double crossfade = _session.Playlist.CrossfadeSec;
        return () => AudioIO.OpenPlaylist(songs, crossfade);
    }

    /// <summary>Play / Pause / Resume, from the button or the Space bar.</summary>
    private void TogglePlay()
    {
        if (_liveConnecting) return;
        if (_output == null)
        {
            if (_liveOn.Checked) StartLivePlayback(); else StartPlayback(_cueSec);
            return;
        }
        if (_output.PlaybackState == PlaybackState.Playing)
        {
            _output.Pause();
            _play.Text = "▶ Play";
            if (_playingLive)
            {
                PauseLive();
                SetStatus("Paused. The stream reconnects when you carry on; the beat program waits.");
            }
            else SetStatus("Paused. Press Play or Space to carry on.");
        }
        else if (_playingLive) ResumeLive();
        else
        {
            _output.Play();
            _play.Text = "❚❚ Pause";
            SetStatus("Playing. Changes are heard right away.");
        }
    }

    /// <summary>Starts playback at <paramref name="startSec"/>. Nothing is rendered ahead: audio is made as it plays.</summary>
    private void StartPlayback(double startSec = 0)
    {
        StopPlayback();
        ReadUiIntoSession();
        IStereoSource source;
        try { source = SourceFactory()(); }
        catch (Exception ex) { ShowError($"Couldn't open the music for playback.\n\n{ex.Message}"); return; }
        if (StartOutput(source, source as IDisposable, startSec)) SetStatus("Playing. Changes are heard right away.");
    }

    /// <summary>Runs <paramref name="source"/> through the entrainment to the sound card. The player disposes
    /// <paramref name="owned"/> when playback ends. False (with the error shown) if the sound card wouldn't start.</summary>
    private bool StartOutput(IStereoSource source, IDisposable? owned, double startSec)
    {
        try
        {
            var stream = new EntrainmentStream(source, _session.Program, _session.Settings) { Bypass = _bypass.Checked };
            _player = new StreamPlayer(stream, owned, _session.Settings.PreventClipping);
            _output = new WaveOutEvent { DesiredLatency = 200 };
            var output = _output;
            // Raised on NAudio's side when the music ends (or the device fails). StopPlayback unhooks this before it
            // stops the output itself, and the guards cover a window that is already closing.
            _onPlaybackStopped = (_, e) =>
            {
                if (_output != output || _closing || IsDisposed || Disposing || !IsHandleCreated) return;
                try
                {
                    BeginInvoke(() =>
                    {
                        if (_output != output || _closing) return;
                        bool finished = _liveStopping;
                        StopPlayback();
                        SetCue(0);
                        if (finished) SetStatus("Program over. Playback stopped.");
                        if (e.Exception != null)
                        {
                            AppLog.Error(e.Exception, "Playback stopped");
                            ShowError($"Playback stopped because of an error.\n\n{e.Exception.Message}");
                        }
                    });
                }
                catch (InvalidOperationException) { } // the window closed in the meantime (also covers ObjectDisposedException)
            };
            output.PlaybackStopped += _onPlaybackStopped;
            output.Init(_player);
            if (startSec > 0) _player.Seek((long)(startSec * _player.WaveFormat.SampleRate));
            output.Play();
        }
        catch (Exception ex)
        {
            StopPlayback();
            owned?.Dispose();
            ShowError($"Couldn't start playback.\n\n{StreamLinks.Redact(ex.Message)}");
            return false;
        }
        _stop.Enabled = true;
        _play.Text = "❚❚ Pause";
        return true;
    }

    private void StopPlayback()
    {
        _liveVersion++;
        _liveConnectCts?.Cancel();
        _liveConnectCts = null;
        if (_liveConnecting) { _liveConnecting = false; SetBusy(false); }
        if (_output != null)
        {
            var o = _output;
            _output = null;
            if (_onPlaybackStopped != null) o.PlaybackStopped -= _onPlaybackStopped;
            _onPlaybackStopped = null;
            o.Stop();
            o.Dispose();
        }
        _player?.Dispose(); // the sound card has stopped pulling, so the decoders can go
        _player = null;
        _live?.Dispose();   // after the sound card: closes the connection, and its thread ends
        _live = null;
        _liveSource = null;
        _playingLive = false;
        _liveDry = false;
        _liveEnded = false;
        _liveHoldSec = null;
        _liveStopping = false;
        _liveFadedShown = false;
        _endNow.Enabled = false;
        _swapVersion++;     // drop any playlist swap still being prepared
        _stop.Enabled = false;
        if (!IsDisposed) _play.Text = "▶ Play";
        _editor.PlayheadSec = _cueSec > 0 ? _cueSec : -1;
    }

    /// <summary>Where Play starts from while stopped; shown as the playhead.</summary>
    private void SetCue(double sec)
    {
        _cueSec = Math.Clamp(sec, 0, Math.Max(0, CurrentLength() - 0.1));
        if (_player == null) _editor.PlayheadSec = _cueSec > 0 ? _cueSec : -1;
        UpdatePlaybackUi();
    }

    /// <summary>Seeks from the bar or the time axis, at most every 30 ms while dragging.</summary>
    private void RequestSeek(double sec)
    {
        if (_liveOn.Checked) return; // a live stream can't seek
        _pendingSeekSec = sec;
        // Move the visible playhead straight away; the audio follows on the timer.
        _editor.PlayheadSec = sec;
        _time.Text = $"{FormatTime(sec)} / {FormatTime(CurrentLength())}";
        if (!_seekTimer.Enabled) { ApplyPendingSeek(); _seekTimer.Start(); }
    }

    private void ApplyPendingSeek()
    {
        if (_pendingSeekSec is not { } sec) { _seekTimer.Stop(); return; }
        _pendingSeekSec = null;
        if (_player != null) _player.Seek((long)(sec * _player.WaveFormat.SampleRate));
        else SetCue(sec);
    }

    /// <summary>
    /// The playlist changed while playing: build the new one off the UI thread, already positioned, and let the
    /// player cross over to it at the same moment. If the sample rate changed, the sound card has to restart.
    /// </summary>
    private async void SwapPlaylistWhilePlaying(double sec)
    {
        if (_player == null) return;
        ReadUiIntoSession();
        int rate = _timeline?.SampleRate ?? DefaultSampleRate;
        if (rate != _player.WaveFormat.SampleRate)
        {
            bool paused = _output?.PlaybackState == PlaybackState.Paused;
            StartPlayback(sec);
            if (paused) TogglePlay();
            return;
        }
        var open = SourceFactory();
        var program = _session.Program.Clone();
        var settings = _session.Settings.Clone();
        bool bypass = _bypass.Checked;
        long frame = (long)(sec * rate);
        int version = ++_swapVersion;
        var player = _player;
        try
        {
            var (stream, source) = await Task.Run(() =>
            {
                var src = open();
                var st = new EntrainmentStream(src, program, settings) { Bypass = bypass };
                st.Seek(frame); // opens and decodes the right song here, not on the audio thread
                return (st, src);
            });
            if (version != _swapVersion || player != _player || _closing || IsDisposed)
            {
                (source as IDisposable)?.Dispose();
                return;
            }
            player.Replace(stream, source as IDisposable, frame);
            player.Update(_session.Program, _session.Settings); // catch any edits made while it was being prepared
        }
        catch (Exception ex) when (!_closing && !IsDisposed)
        {
            AppLog.Error(ex, "Swapping the playlist during playback");
            StartPlayback(sec);
        }
    }

    private void UpdatePlaybackUi()
    {
        double len = CurrentLength();
        double pos = _player != null ? (double)_player.PositionFrames / _player.WaveFormat.SampleRate : _cueSec;
        if (_player != null) _editor.PlayheadSec = _pendingSeekSec ?? pos;
        int max = Math.Max(1, (int)Math.Ceiling(len * 10));
        if (_seek.Maximum != max) _seek.Maximum = max;
        if (!_seek.Capture && _pendingSeekSec == null) _seek.Value = Math.Clamp((int)Math.Round(pos * 10), 0, max);
        if (_pendingSeekSec == null) _time.Text = $"{FormatTime(pos)} / {FormatTime(len)}";
        if (_playingLive && _player != null && !_liveConnecting)
        {
            // The program's time is up: do what "then" says.
            if (!_liveEnded && pos >= len) ApplyLiveEnd(SelectedLiveEnd, len);
            bool faded = _player.EntrainmentFadedOut;
            if (faded != _liveFadedShown) { _liveFadedShown = faded; ShowLiveStatus(); }
            if (_liveSource != null && _output?.PlaybackState == PlaybackState.Playing)
            {
                bool dry = !_liveSource.IsPlayingAudio;
                if (dry != _liveDry) { _liveDry = dry; ShowLiveStatus(); }
            }
        }
        UpdateLiveLight();
    }

    private static string FormatTime(double sec) =>
        TimeSpan.FromSeconds(sec).ToString(sec >= 3600 ? @"h\:mm\:ss" : @"m\:ss");

    /// <summary>Streams the whole session to a file in the background. Clicking the button again cancels.</summary>
    private async Task ExportAsync(bool mp3)
    {
        if (_exportCts != null) { _exportCts.Cancel(); return; } // the button reads "Cancel export" meanwhile
        if (_liveOn.Checked) return; // live streams play only

        var ext = mp3 ? "mp3" : "wav";
        using var dlg = new SaveFileDialog
        {
            Filter = mp3 ? "MP3 audio (320 kbps)|*.mp3" : "WAV audio (16-bit)|*.wav",
            FileName = SuggestedName() + "." + ext,
            InitialDirectory = AppSettings.Existing(_prefs.ExportFolder) ?? "",
        };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        _prefs.ExportFolder = Path.GetDirectoryName(dlg.FileName);

        ReadUiIntoSession();
        var program = _session.Program.Clone();
        var settings = _session.Settings.Clone();
        string path = dlg.FileName;
        var button = mp3 ? _exportMp3 : _exportWav;
        var other = mp3 ? _exportWav : _exportMp3;
        string label = button.Text;
        var openSource = SourceFactory();
        var cts = _exportCts = new CancellationTokenSource();
        var progress = new Progress<double>(v => { if (!IsDisposed) _progress.Value = (int)Math.Round(Math.Clamp(v, 0, 1) * 100); });

        button.Text = "Cancel export";
        other.Enabled = false;
        SetStatus($"Writing {Path.GetFileName(path)}…");
        try
        {
            var result = await Task.Run(() =>
            {
                var source = openSource();
                try { return AudioIO.Export(source, program, settings, path, mp3, progress, cts.Token); }
                finally { (source as IDisposable)?.Dispose(); }
            });
            if (_closing || IsDisposed) return;
            if (result.Cancelled) SetStatus("Export cancelled.");
            else
            {
                double limitedPct = result.FramesWritten > 0 ? 100.0 * result.FramesLimited / result.FramesWritten : 0;
                SetStatus(result.LimiterMinGain < 0.944
                    ? $"Exported {Path.GetFileName(path)}. The limiter caught some peaks (up to {-20 * Math.Log10(result.LimiterMinGain):0.0} dB, {limitedPct:0.#}% of the time)."
                    : $"Exported {Path.GetFileName(path)}.");
            }
        }
        catch (Exception ex) when (!_closing && !IsDisposed)
        {
            ShowError(mp3
                ? $"MP3 export failed. Windows' MP3 encoder needs 44.1 or 48 kHz audio; WAV export always works.\n\n{ex.Message}"
                : $"Export failed.\n\n{ex.Message}");
        }
        catch (Exception) { } // closing anyway
        finally
        {
            _exportCts = null;
            cts.Dispose();
            if (!IsDisposed)
            {
                button.Text = label;
                other.Enabled = !_liveOn.Checked;
                _progress.Value = 0;
                if (_closeWhenExportEnds) BeginInvoke(Close); // the export has stopped: finish closing
            }
        }
    }

    // ───────────────────────────── live stream ─────────────────────────────

    /// <summary>Switching between the playlist and a live stream. The beat program's timeline follows the switch.</summary>
    private void LiveModeChanged()
    {
        bool live = _liveOn.Checked;
        if (_output != null || _liveConnecting) StopPlayback();
        double playlistLen = _timeline != null ? (double)_timeline.TotalFrames / _timeline.SampleRate : _session.LengthSec;
        double old = live ? playlistLen : _session.LengthSec;
        if (!_loadingUi) { _editor.Rescale(old, CurrentLength()); MarkDirty(); }
        _lengthMin.Enabled = _songs.Count == 0 || live;
        _lengthLabel.Text = live ? "Program length (min):" : "Length without music (min):";
        _seek.Enabled = !live;
        _liveEnd.Visible = _endNow.Visible = _streamSettings.Visible = live;
        if (_exportCts == null) _exportWav.Enabled = _exportMp3.Enabled = !live && _play.Enabled;
        if (_loadingUi) return;
        SetCue(0);
        SetStatus(live
            ? "Live stream: paste the station's link, set the program length, then Play. After the program's last point the beat holds steady. Live streams can't be exported."
            : "Back to the playlist.");
    }

    /// <summary>Connects to the station, waits until a few seconds are buffered, then plays it through the entrainment.</summary>
    private async void StartLivePlayback()
    {
        StopPlayback();
        ReadUiIntoSession();
        string? link = ResolveLiveLink(out string template);
        if (template.Length == 0)
        {
            ShowError("Paste a stream link first: the station's .pls link, or its direct stream link.");
            return;
        }
        if (link == null)
        {
            ShowError("This link needs your listen key, but none is saved. Open Stream settings… and paste the key there, or paste the full link with its key in it.");
            return;
        }
        int version = ++_liveVersion;
        var cts = _liveConnectCts = new CancellationTokenSource();
        _liveConnecting = true;
        SetBusy(true, "Connecting to the stream…");
        _stop.Enabled = true; // Stop cancels the connection attempt
        LiveStreamReader? reader = null;
        try
        {
            reader = await LiveStreamReader.OpenAsync(link, cts.Token);
            if (version != _liveVersion || _closing || IsDisposed) return;
            var source = new LiveSource(reader.SampleRate, _prefs.LiveBufferSec);
            RememberStation(reader.StationName, template);
            _liveStation = reader.StationName;
            _liveTitle = "";
            _liveState = "Live";
            HookLive(reader);
            reader.Start(source);
            _live = reader;
            _liveSource = source;
            reader = null; // the form owns it now
            if (!await WaitForBufferAsync(source, version, cts.Token)) return;
            _liveConnecting = false;
            SetBusy(false);
            _playingLive = true;
            if (StartOutput(source, null, 0))
            {
                _endNow.Enabled = true;
                ShowLiveStatus();
            }
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
        catch (Exception ex) when (version == _liveVersion && !_closing && !IsDisposed)
        {
            StopPlayback();
            AppLog.Error(ex, "Connecting to a live stream");
            ShowError($"Couldn't play the stream.\n\n{StreamLinks.Redact(ex.Message)}");
        }
        catch (Exception) { } // stopped or closing meanwhile
        finally
        {
            reader?.Dispose();
            EndLiveConnect(version, cts);
        }
    }

    /// <summary>Pausing a live stream hangs up, like a radio: the buffer empties and the beat program's clock stops.</summary>
    private void PauseLive()
    {
        _live?.Dispose();
        _live = null;
        _liveSource?.Clear();
        _liveDry = false;
    }

    /// <summary>Reconnects after a pause, buffers again, then carries on where the beat program left off.</summary>
    private async void ResumeLive()
    {
        if (_liveSource is not { } source || _output == null) return;
        int version = _liveVersion;
        var cts = _liveConnectCts = new CancellationTokenSource();
        _liveConnecting = true;
        SetBusy(true, "Reconnecting to the stream…");
        LiveStreamReader? reader = null;
        try
        {
            reader = await LiveStreamReader.OpenAsync(ResolveLiveLink(out _) ?? throw new IOException("The listen key is no longer saved. Open Stream settings… to add it."), cts.Token);
            if (version != _liveVersion || _closing || IsDisposed) return;
            if (reader.SampleRate != source.SampleRate)
            {
                // The station changed format while paused: start over at the new rate.
                StartLivePlayback();
                return;
            }
            _liveStation = reader.StationName;
            _liveTitle = "";
            _liveState = "Live";
            HookLive(reader);
            reader.Start(source);
            _live = reader;
            reader = null;
            if (!await WaitForBufferAsync(source, version, cts.Token)) return;
            _liveConnecting = false;
            SetBusy(false);
            _output?.Play();
            _play.Text = "❚❚ Pause";
            ShowLiveStatus();
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
        catch (Exception ex) when (version == _liveVersion && !_closing && !IsDisposed)
        {
            StopPlayback();
            AppLog.Error(ex, "Reconnecting to a live stream after a pause");
            ShowError($"Couldn't reconnect to the stream.\n\n{StreamLinks.Redact(ex.Message)}");
        }
        catch (Exception) { }
        finally
        {
            reader?.Dispose();
            EndLiveConnect(version, cts);
        }
    }

    private void EndLiveConnect(int version, CancellationTokenSource cts)
    {
        if (_liveConnectCts == cts) _liveConnectCts = null;
        cts.Dispose();
        if (version == _liveVersion && _liveConnecting)
        {
            _liveConnecting = false;
            if (!_closing && !IsDisposed) SetBusy(false);
        }
    }

    /// <summary>Waits (without blocking the window) until the start of the stream is buffered. False if stopped meanwhile.</summary>
    private async Task<bool> WaitForBufferAsync(LiveSource source, int version, CancellationToken ct)
    {
        var started = DateTime.UtcNow;
        while (source.BufferedSec < source.StartSec)
        {
            await Task.Delay(100, ct);
            if (version != _liveVersion || _closing || IsDisposed) return false;
            if (DateTime.UtcNow - started > TimeSpan.FromSeconds(30)) break; // play anyway: the source waits for audio itself
            int pct = Math.Min(99, (int)(100 * source.BufferedSec / source.StartSec));
            SetStatus(_liveState == "Live" ? $"Buffering {_liveStation}… {pct}%" : $"{_liveState} {_liveStation}");
        }
        return true;
    }

    /// <summary>The reader's news arrives on its own thread; it's shown only if that reader is still the one playing.</summary>
    private void HookLive(LiveStreamReader reader)
    {
        reader.StatusChanged += state => OnLiveEvent(reader, () => { _liveState = state; ShowLiveStatus(); });
        reader.TitleChanged += title => OnLiveEvent(reader, () => { _liveTitle = title; ShowLiveStatus(); });
    }

    private void OnLiveEvent(LiveStreamReader reader, Action apply)
    {
        if (_closing || IsDisposed || Disposing || !IsHandleCreated) return;
        try { BeginInvoke(() => { if (_live == reader && !_closing && !IsDisposed) apply(); }); }
        catch (InvalidOperationException) { } // the window closed meanwhile
    }

    private void ShowLiveStatus()
    {
        if (!_playingLive || _liveConnecting) return;
        string state = _liveState == "Live" && _liveDry ? "Waiting for audio" : _liveState;
        string text = $"{state}: {_liveStation}";
        if (_liveTitle.Length > 0) text += $" · Now playing: {_liveTitle}";
        if (_liveEnded)
        {
            text += _liveEndApplied switch
            {
                LiveEndAction.Hold => $" · Program over, holding {ProgramForPlayer().HzAt(LivePositionSec()):0.0} Hz",
                LiveEndAction.FadeOut => _player?.EntrainmentFadedOut == true ? " · Entrainment off" : " · Fading out the entrainment",
                _ => " · Fading out, then stopping",
            };
        }
        SetStatus(text);
    }

    /// <summary>The coloured light left of the status: connecting, live (and how much is buffered), dropout, reconnecting.</summary>
    private void UpdateLiveLight()
    {
        bool show = _liveOn.Checked && (_playingLive || _liveConnecting);
        if (_liveLight.Visible != show) _liveLight.Visible = show;
        if (!show) return;
        string word;
        Color color;
        if (_liveConnecting) { word = "Connecting"; color = Color.DarkOrange; }
        else if (_output?.PlaybackState == PlaybackState.Paused) { word = "Paused"; color = SystemColors.GrayText; }
        else if (_liveState.StartsWith("Reconnecting", StringComparison.Ordinal)) { word = "Reconnecting"; color = Color.Firebrick; }
        else if (_liveDry) { word = "Dropout"; color = Color.Firebrick; }
        else { word = "Live"; color = Color.ForestGreen; }
        string text = word == "Live" && _liveSource != null ? $"● Live · {_liveSource.BufferedSec:0.0} s buffered" : $"● {word}";
        if (_liveLight.Text != text) _liveLight.Text = text;
        if (_liveLight.ForeColor != color) _liveLight.ForeColor = color;
    }

    /// <summary>A pasted link with a key in it: the key is saved (encrypted) and the box keeps the link with {key}.</summary>
    private void OnLiveLinkChanged()
    {
        if (_settingLink || _loadingUi) return;
        MarkDirty();
        string text = _liveLink.Text.Trim();
        if (text.Length > 0 && !_liveOn.Checked) _liveOn.Checked = true;
        var (link, key) = StreamLinks.SplitKey(text);
        if (key == null) return;
        try { StreamKeyStore.Save(_prefs, key); }
        catch (Exception ex)
        {
            AppLog.Error(ex, "Saving the listen key");
            ShowError($"Couldn't save the listen key.\n\n{ex.Message}");
            return;
        }
        BeginInvoke(() => SetLinkText(link)); // not from inside the box's own change event
        SetStatus("Your listen key was taken out of the link and saved, encrypted for your Windows account. The link shows {key} where it goes.");
    }

    private void SetLinkText(string text)
    {
        _settingLink = true;
        try
        {
            _liveLink.Text = text;
            _liveLink.SelectionStart = text.Length;
        }
        finally { _settingLink = false; }
    }

    /// <summary>The link to play: a recent station's (picked by name) or what's in the box, with the saved key put
    /// back in. Null if it needs a key and none is saved. <paramref name="template"/> is the link without the key.</summary>
    private string? ResolveLiveLink(out string template)
    {
        template = LiveTemplate(out _);
        if (!StreamLinks.NeedsKey(template)) return template;
        string? key = StreamKeyStore.Load(_prefs);
        return key == null ? null : StreamLinks.InsertKey(template, key);
    }

    /// <summary>The link in the box (or the recent station picked by name), with any key taken out.</summary>
    private string LiveTemplate(out string? name)
    {
        string text = _liveLink.Text.Trim();
        var recent = _prefs.RecentStations.FirstOrDefault(s => s.Name == text);
        name = recent?.Name;
        return StreamLinks.SplitKey(recent?.Link ?? text).Link;
    }

    /// <summary>Puts a station that just connected at the top of the recent list (at most 10).</summary>
    private void RememberStation(string name, string template)
    {
        var list = _prefs.RecentStations;
        list.RemoveAll(s => s.Link == template || s.Name == name);
        list.Insert(0, new RecentStation { Name = name, Link = template });
        if (list.Count > 10) list.RemoveRange(10, list.Count - 10);
        _prefs.Save();
        RefreshRecentStations();
    }

    private void RefreshRecentStations()
    {
        string text = _liveLink.Text;
        _settingLink = true;
        try
        {
            _liveLink.BeginUpdate();
            _liveLink.Items.Clear();
            foreach (var s in _prefs.RecentStations) _liveLink.Items.Add(s);
            _liveLink.EndUpdate();
            _liveLink.Text = text;
        }
        finally { _settingLink = false; }
    }

    private void OpenStreamSettings()
    {
        using var dlg = new StreamSettingsForm(_prefs);
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        RefreshRecentStations();
        SetStatus(StreamKeyStore.HasKey(_prefs)
            ? "Stream settings saved. Your listen key is stored, encrypted."
            : "Stream settings saved. No listen key is stored.");
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, string lParam);

    private LiveEndAction SelectedLiveEnd => (LiveEndAction)Math.Max(0, _liveEnd.SelectedIndex);

    private double LivePositionSec() => _player != null ? (double)_player.PositionFrames / _player.WaveFormat.SampleRate : 0;

    /// <summary>The program the player should follow: the session's, or (once a live program holds) the same up to
    /// the hold and flat after it.</summary>
    private BeatProgram ProgramForPlayer() =>
        _playingLive && _liveHoldSec is { } h ? _session.Program.HoldFrom(h) : _session.Program;

    /// <summary>End now: does what "then" says, right away. Pressed again after an ending, it takes the next step
    /// (holding becomes a fade-out, a fade-out becomes a stop).</summary>
    private void EndLiveNow()
    {
        if (!_playingLive || _player == null) return;
        var action = SelectedLiveEnd;
        if (_liveEnded && action <= _liveEndApplied) action = (LiveEndAction)Math.Min((int)LiveEndAction.Stop, (int)_liveEndApplied + 1);
        ApplyLiveEnd(action, LivePositionSec());
    }

    /// <summary>Ends a live program at <paramref name="atSec"/>: hold the beat there, or fade the entrainment out from there.</summary>
    private void ApplyLiveEnd(LiveEndAction action, double atSec)
    {
        if (_player == null) return;
        _liveEnded = true;
        _liveEndApplied = action;
        if (action == LiveEndAction.Hold)
        {
            _liveHoldSec ??= atSec;
            _player.Update(ProgramForPlayer(), _session.Settings);
        }
        else _player.EndEntrainment((long)(atSec * _player.WaveFormat.SampleRate));
        if (action == LiveEndAction.Stop && !_liveStopping)
        {
            // Everything fades together over the ease-out time (at least 3 s), then playback stops by itself.
            _liveStopping = true;
            _player.FadeOutAndStop(Math.Max(LiveStopFadeSec, _session.Settings.EaseOutSec));
        }
        // While holding, End now still fades out; after a fade-out, it stops.
        _endNow.Enabled = action != LiveEndAction.Stop;
        ShowLiveStatus();
    }

    // ───────────────────────────── helpers ─────────────────────────────

    private void SetBusy(bool busy, string? message = null)
    {
        _play.Enabled = !busy;
        if (_exportCts == null) _exportWav.Enabled = _exportMp3.Enabled = !busy && !_liveOn.Checked;
        _progress.Style = ProgressBarStyle.Continuous;
        if (!busy) _progress.Value = 0;
        if (message != null) SetStatus(message);
        UseWaitCursor = busy && _output == null;
    }

    private void SetStatus(string text)
    {
        if (_status.Text == text) return;
        _status.Text = text;
        _statusTip.SetToolTip(_status, text);
    }

    private void ShowError(string text) => MessageBox.Show(this, text, "Mind Studio", MessageBoxButtons.OK, MessageBoxIcon.Warning);
}

internal interface IChangeNotifier
{
    event EventHandler? Changed;
}

/// <summary>One "entrain the music" method: on/off, strength, and pulse shape.</summary>
internal sealed class EffectRow : TableLayoutPanel, IChangeNotifier
{
    private readonly CheckBox _on;
    private readonly TrackBar _depth = new() { Minimum = 0, Maximum = 100, TickFrequency = 10, Width = 150, Height = 30 };
    private readonly TrackBar _sharp = new() { Minimum = 0, Maximum = 100, TickFrequency = 10, Width = 150, Height = 30 };
    private readonly Label _depthValue = new() { AutoSize = true, Padding = new Padding(0, 6, 0, 0) };
    public event EventHandler? Changed;

    public EffectRow(string title, string help)
    {
        ColumnCount = 3; AutoSize = true; Margin = new Padding(0, 0, 0, 8);
        _on = new CheckBox { Text = title, AutoSize = true, Font = new Font("Segoe UI", 9f, FontStyle.Bold) };
        Controls.Add(_on, 0, 0); SetColumnSpan(_on, 3);
        var helpLabel = new Label { Text = help, AutoSize = true, MaximumSize = new Size(380, 0), ForeColor = SystemColors.GrayText, Tag = MainForm.WrapTag };
        Controls.Add(helpLabel, 0, 1); SetColumnSpan(helpLabel, 3);
        Controls.Add(new Label { Text = "Strength", AutoSize = true, Padding = new Padding(0, 6, 0, 0) }, 0, 2);
        Controls.Add(_depth, 1, 2);
        Controls.Add(_depthValue, 2, 2);
        Controls.Add(new Label { Text = "Smooth ↔ sharp", AutoSize = true, Padding = new Padding(0, 6, 0, 0) }, 0, 3);
        Controls.Add(_sharp, 1, 3);

        _on.CheckedChanged += (_, _) => { UpdateEnabled(); Changed?.Invoke(this, EventArgs.Empty); };
        _depth.ValueChanged += (_, _) => { _depthValue.Text = $"{_depth.Value}%"; Changed?.Invoke(this, EventArgs.Empty); };
        _sharp.ValueChanged += (_, _) => Changed?.Invoke(this, EventArgs.Empty);
    }

    private void UpdateEnabled() => _depth.Enabled = _sharp.Enabled = _on.Checked;

    public void Set(MusicEffect e)
    {
        _on.Checked = e.Enabled;
        _depth.Value = (int)Math.Round(Math.Clamp(e.Depth, 0, 1) * 100);
        _sharp.Value = (int)Math.Round(Math.Clamp(e.Sharpness, 0, 1) * 100);
        _depthValue.Text = $"{_depth.Value}%";
        UpdateEnabled();
    }

    public void Get(MusicEffect e)
    {
        e.Enabled = _on.Checked;
        e.Depth = _depth.Value / 100.0;
        e.Sharpness = _sharp.Value / 100.0;
    }
}

/// <summary>One optional tone layer: kind, pitch, volume and (isochronic) pulse shape.</summary>
internal sealed class ToneRow : TableLayoutPanel, IChangeNotifier
{
    private readonly CheckBox _on;
    private readonly ComboBox _kind = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 200 };
    private readonly NumericUpDown _pitch = new() { Minimum = 40, Maximum = 1200, Increment = 10, Width = 70 };
    private readonly TrackBar _volume = new() { Minimum = -60, Maximum = -6, TickFrequency = 6, Width = 150, Height = 30 };
    private readonly Label _volumeValue = new() { AutoSize = true, Padding = new Padding(0, 6, 0, 0) };
    private readonly TrackBar _sharp = new() { Minimum = 0, Maximum = 100, TickFrequency = 10, Width = 150, Height = 30 };
    private readonly Label _sharpLabel = new() { Text = "Smooth ↔ sharp", AutoSize = true, Padding = new Padding(0, 6, 0, 0) };
    public event EventHandler? Changed;

    private static readonly (ToneKind Kind, string Label)[] Kinds =
    {
        (ToneKind.Binaural, "Binaural (headphones)"),
        (ToneKind.Monaural, "Monaural"),
        (ToneKind.Isochronic, "Isochronic"),
    };

    public ToneRow(string title)
    {
        ColumnCount = 3; AutoSize = true; Margin = new Padding(0, 0, 0, 8);
        _on = new CheckBox { Text = title, AutoSize = true, Font = new Font("Segoe UI", 9f, FontStyle.Bold) };
        foreach (var k in Kinds) _kind.Items.Add(k.Label);
        Controls.Add(_on, 0, 0); SetColumnSpan(_on, 3);
        Controls.Add(new Label { Text = "Type", AutoSize = true, Padding = new Padding(0, 6, 0, 0) }, 0, 1);
        Controls.Add(_kind, 1, 1); SetColumnSpan(_kind, 2);
        Controls.Add(new Label { Text = "Pitch (Hz)", AutoSize = true, Padding = new Padding(0, 6, 0, 0) }, 0, 2);
        Controls.Add(_pitch, 1, 2);
        Controls.Add(new Label { Text = "Volume", AutoSize = true, Padding = new Padding(0, 6, 0, 0) }, 0, 3);
        Controls.Add(_volume, 1, 3);
        Controls.Add(_volumeValue, 2, 3);
        Controls.Add(_sharpLabel, 0, 4);
        Controls.Add(_sharp, 1, 4);

        _on.CheckedChanged += (_, _) => { UpdateEnabled(); Raise(); };
        _kind.SelectedIndexChanged += (_, _) => { UpdateEnabled(); Raise(); };
        _pitch.ValueChanged += (_, _) => Raise();
        _volume.ValueChanged += (_, _) => { _volumeValue.Text = $"{_volume.Value} dB"; Raise(); };
        _sharp.ValueChanged += (_, _) => Raise();
    }

    private void Raise() => Changed?.Invoke(this, EventArgs.Empty);

    private void UpdateEnabled()
    {
        _kind.Enabled = _pitch.Enabled = _volume.Enabled = _on.Checked;
        bool iso = _kind.SelectedIndex >= 0 && Kinds[_kind.SelectedIndex].Kind == ToneKind.Isochronic;
        _sharp.Visible = _sharpLabel.Visible = iso;
        _sharp.Enabled = _on.Checked;
    }

    public void Set(ToneLayer t)
    {
        _on.Checked = t.Enabled;
        _kind.SelectedIndex = Math.Max(0, Array.FindIndex(Kinds, k => k.Kind == t.Kind));
        _pitch.Value = (decimal)Math.Clamp(t.PitchHz, 40, 1200);
        _volume.Value = (int)Math.Round(Math.Clamp(t.VolumeDb, -60, -6));
        _sharp.Value = (int)Math.Round(Math.Clamp(t.Sharpness, 0, 1) * 100);
        _volumeValue.Text = $"{_volume.Value} dB";
        UpdateEnabled();
    }

    public void Get(ToneLayer t)
    {
        t.Enabled = _on.Checked;
        t.Kind = Kinds[Math.Max(0, _kind.SelectedIndex)].Kind;
        t.PitchHz = (double)_pitch.Value;
        t.VolumeDb = _volume.Value;
        t.Sharpness = _sharp.Value / 100.0;
    }
}
