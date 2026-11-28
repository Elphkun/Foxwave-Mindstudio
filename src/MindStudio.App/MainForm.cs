using MindStudio.Engine;
using NAudio.Wave;

namespace MindStudio.App;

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
    private bool _closeWhenExportEnds;          // closing was postponed until a running export has cancelled cleanly
    private bool _loadingUi;

    // Playback
    private WaveOutEvent? _output;
    private StreamPlayer? _player;
    private IDisposable? _playerSource;    // the file decoder feeding playback
    private EventHandler<StoppedEventArgs>? _onPlaybackStopped;

    // Controls
    private readonly ListView _songList = new()
    {
        View = View.Details, FullRowSelect = true, HideSelection = false, AllowDrop = true, MultiSelect = true,
        HeaderStyle = ColumnHeaderStyle.Nonclickable, Dock = DockStyle.Fill,
    };
    private readonly NumericUpDown _crossfade = new() { Minimum = 0, Maximum = 20, DecimalPlaces = 1, Increment = 0.5m, Width = 56 };
    private readonly Label _playlistTotal = new() { AutoSize = true, UseMnemonic = false, Padding = new Padding(12, 6, 0, 0), ForeColor = SystemColors.GrayText };
    private readonly NumericUpDown _lengthMin = new() { Minimum = 1, Maximum = 180, Value = 10, Width = 60 };
    private readonly ComboBox _preset = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 220, DropDownWidth = 360, MaxDropDownItems = 24 };
    private readonly Label _presetInfo = new() { AutoSize = true, UseMnemonic = false, Padding = new Padding(8, 6, 0, 0), ForeColor = SystemColors.GrayText };
    private readonly BeatProgramEditor _editor = new() { Dock = DockStyle.Fill };
    private readonly Button _play = new() { Text = "▶ Play", AutoSize = true };
    private readonly Button _stop = new() { Text = "■ Stop", AutoSize = true, Enabled = false };
    private readonly CheckBox _bypass = new() { Text = "Hear original", AutoSize = true, Padding = new Padding(8, 5, 0, 0) };
    private readonly TrackBar _seek = new() { Minimum = 0, Maximum = 1000, TickStyle = TickStyle.None, Width = 260, Enabled = false };
    private readonly Label _time = new() { AutoSize = true, Text = "0:00 / 0:00", Padding = new Padding(0, 7, 12, 0) };
    private readonly Button _exportWav = new() { Text = "Export WAV…", AutoSize = true };
    private readonly Button _exportMp3 = new() { Text = "Export MP3…", AutoSize = true };
    private readonly ProgressBar _progress = new() { Width = 140, Height = 18, Margin = new Padding(8, 8, 8, 0) };
    private readonly Label _status = new() { AutoSize = true, UseMnemonic = false, Padding = new Padding(0, 7, 0, 0) };
    private readonly System.Windows.Forms.Timer _uiTimer = new() { Interval = 100 };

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

        BuildLayout();
        WireEvents();

        _preset.Items.AddRange(Presets.All);
        _preset.Items.AddRange(LocalMwsPresets().ToArray());
        _preset.Items.Add("Custom");
        ApplySessionToUi();
        RefreshSongList();
        _preset.SelectedIndex = 0;
        SetStatus("Add music to the playlist (or drop files on it), or press Play to hear tones on their own.");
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
        var openSession = new Button { Text = "Open session…", AutoSize = true };
        var saveSession = new Button { Text = "Save session…", AutoSize = true };
        openSession.Click += async (_, _) => await OpenSessionAsync();
        saveSession.Click += (_, _) => SaveSession();

        var top = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(8, 8, 8, 4), WrapContents = false };
        top.Controls.AddRange(new Control[]
        {
            new Label { Text = "Length without music (min):", AutoSize = true, Padding = new Padding(0, 7, 0, 0) }, _lengthMin,
            new Label { Width = 24 }, openSession, saveSession,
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
        var songFooter = new FlowLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, WrapContents = false, Padding = new Padding(0, 4, 0, 0) };
        songFooter.Controls.AddRange(new Control[]
        {
            new Label { Text = "Crossfade between songs (s):", AutoSize = true, Padding = new Padding(0, 6, 0, 0) }, _crossfade, _playlistTotal,
        });
        var playlistBox = new GroupBox { Text = "Music (plays in order, crossfaded; drop files here; empty = tones only)", Dock = DockStyle.Fill, Padding = new Padding(8) };
        playlistBox.Controls.Add(songFooter);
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
            Text = "Click to add a point · drag to move · double-click to type Hz · right-click to delete · Ctrl+Z / Ctrl+Y undo, redo. The beat glides in a straight line between points.",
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
        left.RowStyles.Add(new RowStyle(SizeType.Absolute, LogicalToDeviceUnits(190)));
        left.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        left.Controls.Add(playlistBox, 0, 0);
        left.Controls.Add(programBox, 0, 1);
        middle.Controls.Add(left, 0, 0);
        middle.Controls.Add(right, 1, 0);

        var bottom = new FlowLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, Padding = new Padding(8, 6, 8, 8), WrapContents = false };
        bottom.Controls.AddRange(new Control[] { _play, _stop, _bypass, _seek, _time, _exportWav, _exportMp3, _progress, _status });

        Controls.Add(middle);
        Controls.Add(bottom);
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
            if (_loadingUi || _songs.Count > 0) return;
            double old = _session.LengthSec;
            _session.LengthSec = (double)_lengthMin.Value * 60;
            _editor.Rescale(old, _session.LengthSec); // stretches the points and the undo history together
            SettingsChanged();
        };
        _crossfade.ValueChanged += (_, _) =>
        {
            if (_loadingUi) return;
            _session.Playlist.CrossfadeSec = (double)_crossfade.Value;
            PlaylistChanged();
        };
        _songList.DragEnter += (_, e) =>
            e.Effect = e.Data?.GetDataPresent(DataFormats.FileDrop) == true && !_probing ? DragDropEffects.Copy : DragDropEffects.None;
        _songList.DragDrop += async (_, e) =>
        {
            if (e.Data?.GetData(DataFormats.FileDrop) is string[] files) await AddSongsAsync(files);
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

        _play.Click += (_, _) => StartPlayback();
        _stop.Click += (_, _) => StopPlayback();
        _bypass.CheckedChanged += (_, _) => { if (_player != null) _player.Stream.Bypass = _bypass.Checked; };
        _seek.Scroll += (_, _) =>
        {
            if (_player != null) _player.Seek((long)(_seek.Value / 1000.0 * _player.LengthFrames));
        };
        _exportWav.Click += async (_, _) => await ExportAsync(mp3: false);
        _exportMp3.Click += async (_, _) => await ExportAsync(mp3: true);

        _uiTimer.Tick += (_, _) => UpdatePlaybackUi();
        FormClosing += (_, e) =>
        {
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
        };
        FormClosed += (_, _) => _uiTimer.Dispose();
    }

    /// <summary>While playing, hand the new settings and beat program to the stream: they're heard within a block.</summary>
    private void SettingsChanged()
    {
        if (_player != null)
        {
            _player.Stream.Update(_session.Program, _session.Settings);
            SetStatus("Updated.");
        }
        else SetStatus("Settings changed. Press Play to hear them.");
    }

    // ───────────────────────────── session <-> UI ─────────────────────────────

    private double CurrentLength() => _timeline != null ? (double)_timeline.TotalFrames / _timeline.SampleRate : _session.LengthSec;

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
    }

    private void SetPresetSilently(int index)
    {
        _loadingUi = true;
        try { _preset.SelectedIndex = index; } finally { _loadingUi = false; }
    }

    // ───────────────────────────── files ─────────────────────────────

    private async Task AddSongsDialogAsync()
    {
        using var dlg = new OpenFileDialog { Filter = AudioIO.OpenFilter, Title = "Add music or soundscapes", Multiselect = true };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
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
        double old = CurrentLength();
        double? playingAt = _player != null ? (double)_player.PositionFrames / _player.WaveFormat.SampleRate : null;

        _session.Playlist.Entries = _songs.Select(s => s.Entry).ToList();
        _timeline = _songs.Count > 0 ? AudioIO.Timeline(_songs, _session.Playlist.CrossfadeSec) : null;
        double now = CurrentLength();
        if (stretch) _editor.Rescale(old, now); else _editor.LengthSec = now;
        _lengthMin.Enabled = _songs.Count == 0;
        RefreshSongList();

        if (playingAt is { } t) StartPlayback(Math.Min(t, Math.Max(0, now - 1)));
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
        using var dlg = new OpenFileDialog
        {
            Filter = "Sessions (*.mindsession, *.mws)|*.mindsession;*.mws|Mind Studio session|*.mindsession|Mind WorkStation session|*.mws|All files|*.*",
        };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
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
            using var locate = new OpenFileDialog { Filter = AudioIO.OpenFilter, Title = $"Locate “{name}”", FileName = name };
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
        _lengthMin.Enabled = _songs.Count == 0;
        RefreshSongList();
        SetPresetSilently(_preset.Items.Count - 1);
        _presetInfo.Text = "Loaded from session file.";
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
        var imported = result.Session;
        bool hasMusic = _songs.Count > 0;
        if (hasMusic)
        {
            imported.Program.Rescale(result.OriginalLengthSec, CurrentLength());
            imported.Playlist = _session.Playlist;
        }
        _session = imported;
        ApplySessionToUi();
        _lengthMin.Enabled = !hasMusic;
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

    private void SaveSession()
    {
        ReadUiIntoSession();
        using var dlg = new SaveFileDialog { Filter = "Mind Studio session|*.mindsession", FileName = SuggestedName() + ".mindsession" };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        try { _session.Save(dlg.FileName); SetStatus($"Saved {Path.GetFileName(dlg.FileName)}."); }
        catch (Exception ex) { ShowError($"Couldn't save the session.\n\n{ex.Message}"); }
    }

    private string SuggestedName()
    {
        string baseName = _songs.Count > 0 ? _songs[0].Title + (_songs.Count > 1 ? $" + {_songs.Count - 1} more" : "") : "tones";
        string preset = _preset.SelectedItem is Preset p ? p.Name.Split(' ')[0].ToLowerInvariant() : "custom";
        return $"{baseName} - {preset}";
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

    /// <summary>Starts (or restarts) playback from the beginning. Nothing is rendered ahead: audio is made as it plays.</summary>
    private void StartPlayback(double startSec = 0)
    {
        StopPlayback();
        ReadUiIntoSession();
        IStereoSource source;
        try { source = SourceFactory()(); }
        catch (Exception ex) { ShowError($"Couldn't open the music for playback.\n\n{ex.Message}"); return; }

        try
        {
            var stream = new EntrainmentStream(source, _session.Program, _session.Settings) { Bypass = _bypass.Checked };
            _player = new StreamPlayer(stream, _session.Settings.PreventClipping);
            _playerSource = source as IDisposable;
            _output = new WaveOutEvent { DesiredLatency = 200 };
            var output = _output;
            // Raised on NAudio's side when the music ends (or the device fails). StopPlayback unhooks this before it
            // stops the output itself, and the guards cover a window that is already closing.
            _onPlaybackStopped = (_, _) =>
            {
                if (_output != output || _closing || IsDisposed || Disposing || !IsHandleCreated) return;
                try { BeginInvoke(() => { if (_output == output && !_closing) StopPlayback(); }); }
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
            (source as IDisposable)?.Dispose();
            ShowError($"Couldn't start playback.\n\n{ex.Message}");
            return;
        }
        _stop.Enabled = true;
        _seek.Enabled = true;
        _uiTimer.Start();
        SetStatus("Playing. Changes are heard right away.");
    }

    private void StopPlayback()
    {
        _uiTimer.Stop();
        if (_output != null)
        {
            var o = _output;
            _output = null;
            if (_onPlaybackStopped != null) o.PlaybackStopped -= _onPlaybackStopped;
            _onPlaybackStopped = null;
            o.Stop();
            o.Dispose();
        }
        _player = null;
        _playerSource?.Dispose();
        _playerSource = null;
        _stop.Enabled = false;
        _seek.Enabled = false;
        _editor.PlayheadSec = -1;
    }

    private void UpdatePlaybackUi()
    {
        if (_player == null) return;
        int sr = _player.WaveFormat.SampleRate;
        double pos = (double)_player.PositionFrames / sr, len = (double)_player.LengthFrames / sr;
        _editor.PlayheadSec = pos;
        if (!_seek.Capture) _seek.Value = len > 0 ? (int)Math.Clamp(pos / len * 1000, 0, 1000) : 0;
        _time.Text = $"{FormatTime(pos)} / {FormatTime(len)}";
    }

    private static string FormatTime(double sec) =>
        TimeSpan.FromSeconds(sec).ToString(sec >= 3600 ? @"h\:mm\:ss" : @"m\:ss");

    /// <summary>Streams the whole session to a file in the background. Clicking the button again cancels.</summary>
    private async Task ExportAsync(bool mp3)
    {
        if (_exportCts != null) { _exportCts.Cancel(); return; } // the button reads "Cancel export" meanwhile

        var ext = mp3 ? "mp3" : "wav";
        using var dlg = new SaveFileDialog
        {
            Filter = mp3 ? "MP3 audio (320 kbps)|*.mp3" : "WAV audio (16-bit)|*.wav",
            FileName = SuggestedName() + "." + ext,
        };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;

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
                other.Enabled = true;
                _progress.Value = 0;
                if (_closeWhenExportEnds) BeginInvoke(Close); // the export has stopped: finish closing
            }
        }
    }

    // ───────────────────────────── helpers ─────────────────────────────

    private void SetBusy(bool busy, string? message = null)
    {
        _play.Enabled = !busy;
        if (_exportCts == null) _exportWav.Enabled = _exportMp3.Enabled = !busy;
        _progress.Style = ProgressBarStyle.Continuous;
        if (!busy) _progress.Value = 0;
        if (message != null) SetStatus(message);
        UseWaitCursor = busy && _output == null;
    }

    private void SetStatus(string text) => _status.Text = text;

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
