using MindStudio.Engine;
using NAudio.Wave;

namespace MindStudio.App;

internal sealed class MainForm : Form
{
    private const int DefaultSampleRate = 44100;

    // State
    private Session _session = new();
    private MusicInfo? _music;             // the music file (streamed, never fully decoded), or null for tones only
    private CancellationTokenSource? _exportCts;
    private bool _loadingUi;

    // Playback
    private WaveOutEvent? _output;
    private StreamPlayer? _player;
    private IDisposable? _playerSource;    // the file decoder feeding playback

    // Controls
    private readonly Label _musicLabel = new() { AutoSize = true, UseMnemonic = false, Text = "No music loaded: tones only", Padding = new Padding(0, 7, 12, 0) };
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
        _preset.SelectedIndex = 0;
        SetStatus("Open a music file, or press Play to hear tones on their own.");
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
        var openMusic = new Button { Text = "Open music…", AutoSize = true };
        var clearMusic = new Button { Text = "Tones only", AutoSize = true };
        var openSession = new Button { Text = "Open session…", AutoSize = true };
        var saveSession = new Button { Text = "Save session…", AutoSize = true };
        openMusic.Click += async (_, _) => await OpenMusicAsync();
        clearMusic.Click += (_, _) => ClearMusic();
        openSession.Click += async (_, _) => await OpenSessionAsync();
        saveSession.Click += (_, _) => SaveSession();

        var top = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(8, 8, 8, 4), WrapContents = false };
        top.Controls.AddRange(new Control[]
        {
            openMusic, clearMusic, _musicLabel,
            new Label { Text = "Length without music (min):", AutoSize = true, Padding = new Padding(0, 7, 0, 0) }, _lengthMin,
            new Label { Width = 24 }, openSession, saveSession,
        });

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
        middle.Controls.Add(programBox, 0, 0);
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
            if (_loadingUi || _music != null) return;
            double old = _session.LengthSec;
            _session.LengthSec = (double)_lengthMin.Value * 60;
            _session.Program.Rescale(old, _session.LengthSec);
            _editor.LengthSec = _session.LengthSec;
            _editor.Program = _session.Program;
            SettingsChanged();
        };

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
        FormClosing += (_, _) => { _exportCts?.Cancel(); StopPlayback(); };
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

    private double CurrentLength() => _music?.DurationSec ?? _session.LengthSec;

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

    private async Task OpenMusicAsync(string? path = null)
    {
        if (path == null)
        {
            using var dlg = new OpenFileDialog { Filter = AudioIO.OpenFilter, Title = "Choose music or a soundscape" };
            if (dlg.ShowDialog(this) != DialogResult.OK) return;
            path = dlg.FileName;
        }
        StopPlayback();
        SetBusy(true, $"Loading {Path.GetFileName(path)}…");
        try
        {
            var music = await Task.Run(() => AudioIO.Probe(path));
            double old = CurrentLength();
            _music = music;
            _session.MusicPath = path;
            _session.Program.Rescale(old, music.DurationSec);
            _editor.LengthSec = music.DurationSec;
            _editor.Program = _session.Program;
            _lengthMin.Enabled = false;
            _musicLabel.Text = $"{Path.GetFileName(path)}  ({FormatTime(music.DurationSec)}, {music.SampleRate} Hz)";
            SetStatus("Music loaded. The beat program was stretched to fit it.");
        }
        catch (Exception ex)
        {
            ShowError($"Couldn't read that file. Windows may not have a decoder for it; try MP3 or WAV.\n\n{ex.Message}");
        }
        finally { SetBusy(false); }
    }

    private void ClearMusic()
    {
        StopPlayback();
        double old = CurrentLength();
        _music = null;
        _session.MusicPath = null;
        _session.LengthSec = (double)_lengthMin.Value * 60;
        _session.Program.Rescale(old, _session.LengthSec);
        _editor.LengthSec = _session.LengthSec;
        _editor.Program = _session.Program;
        _lengthMin.Enabled = true;
        _musicLabel.Text = "No music loaded: tones only";
        SetStatus("Tones only. Switch on a tone layer on the right, then Play.");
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
        try
        {
            StopPlayback();
            _session = Session.Load(dlg.FileName);
            _music = null;
            _lengthMin.Enabled = true;
            _musicLabel.Text = "No music loaded: tones only";
            ApplySessionToUi();
            SetPresetSilently(_preset.Items.Count - 1);
            _presetInfo.Text = "Loaded from session file.";
            if (_session.MusicPath is { } mp)
            {
                if (File.Exists(mp)) await LoadMusicKeepingProgram(mp);
                else ShowError($"The session's music file wasn't found:\n{mp}\n\nUse Open music… to pick it again.");
            }
            SetStatus($"Opened {Path.GetFileName(dlg.FileName)}.");
        }
        catch (Exception ex) { ShowError($"Couldn't open that session.\n\n{ex.Message}"); }
    }

    /// <summary>
    /// Imports a Mind WorkStation session. MWS sessions carry no music of their own (their sound beds were MWS files),
    /// so any music already open stays open and the program is stretched to fit it, the same way presets are.
    /// </summary>
    private void OpenMwsSession(string path)
    {
        MwsImportResult result;
        try { result = MwsImporter.Load(path); }
        catch (Exception ex) { ShowError($"Couldn't read that Mind WorkStation session.\n\n{ex.Message}"); return; }

        StopPlayback();
        var imported = result.Session;
        if (_music != null)
        {
            imported.Program.Rescale(result.OriginalLengthSec, _music.DurationSec);
            imported.MusicPath = _session.MusicPath;
        }
        _session = imported;
        ApplySessionToUi();
        if (_music == null) _lengthMin.Enabled = true;
        SetPresetSilently(_preset.Items.Count - 1);
        _presetInfo.Text = $"From Mind WorkStation: {result.Title}";

        string lengthNote = _music != null
            ? $"Its {result.OriginalLengthSec / 60:0.#}-minute program was stretched to fit your music."
            : $"It runs {result.OriginalLengthSec / 60:0.#} minutes as tones only. Open music to entrain it.";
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

    /// <summary>Loads the session's music without stretching its saved beat program.</summary>
    private async Task LoadMusicKeepingProgram(string path)
    {
        SetBusy(true, $"Loading {Path.GetFileName(path)}…");
        try
        {
            _music = await Task.Run(() => AudioIO.Probe(path));
            _editor.LengthSec = _music.DurationSec;
            _editor.Program = _session.Program;
            _lengthMin.Enabled = false;
            _musicLabel.Text = $"{Path.GetFileName(path)}  ({FormatTime(_music.DurationSec)}, {_music.SampleRate} Hz)";
        }
        finally { SetBusy(false); }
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
        string baseName = _session.MusicPath != null ? Path.GetFileNameWithoutExtension(_session.MusicPath) : "tones";
        string preset = _preset.SelectedItem is Preset p ? p.Name.Split(' ')[0].ToLowerInvariant() : "custom";
        return $"{baseName} - {preset}";
    }

    // ───────────────────────────── render, play, export ─────────────────────────────

    /// <summary>A fresh source for the current session: the music file decoded on the fly, or silence for tones only.</summary>
    private IStereoSource OpenSource() => _music != null
        ? new FileSource(_music.Path)
        : new SilenceSource(_session.LengthSec, DefaultSampleRate);

    /// <summary>Starts (or restarts) playback from the beginning. Nothing is rendered ahead: audio is made as it plays.</summary>
    private void StartPlayback()
    {
        StopPlayback();
        ReadUiIntoSession();
        IStereoSource source;
        try { source = OpenSource(); }
        catch (Exception ex) { ShowError($"Couldn't open the music for playback.\n\n{ex.Message}"); return; }

        try
        {
            var stream = new EntrainmentStream(source, _session.Program, _session.Settings) { Bypass = _bypass.Checked };
            _player = new StreamPlayer(stream, _session.Settings.PreventClipping);
            _playerSource = source as IDisposable;
            _output = new WaveOutEvent { DesiredLatency = 200 };
            var output = _output;
            output.PlaybackStopped += (_, _) => BeginInvoke(() => { if (_output == output) StopPlayback(); });
            output.Init(_player);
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
        var cts = _exportCts = new CancellationTokenSource();
        var progress = new Progress<double>(v => _progress.Value = (int)Math.Round(Math.Clamp(v, 0, 1) * 100));

        button.Text = "Cancel export";
        other.Enabled = false;
        SetStatus($"Writing {Path.GetFileName(path)}…");
        try
        {
            var result = await Task.Run(() =>
            {
                var source = OpenSource();
                try { return AudioIO.Export(source, program, settings, path, mp3, progress, cts.Token); }
                finally { (source as IDisposable)?.Dispose(); }
            });
            if (result.Cancelled) SetStatus("Export cancelled.");
            else
            {
                double limitedPct = result.FramesWritten > 0 ? 100.0 * result.FramesLimited / result.FramesWritten : 0;
                SetStatus(result.LimiterMinGain < 0.944
                    ? $"Exported {Path.GetFileName(path)}. The limiter caught some peaks (up to {-20 * Math.Log10(result.LimiterMinGain):0.0} dB, {limitedPct:0.#}% of the time)."
                    : $"Exported {Path.GetFileName(path)}.");
            }
        }
        catch (Exception ex)
        {
            ShowError(mp3
                ? $"MP3 export failed. Windows' MP3 encoder needs 44.1 or 48 kHz audio; WAV export always works.\n\n{ex.Message}"
                : $"Export failed.\n\n{ex.Message}");
        }
        finally
        {
            _exportCts = null;
            cts.Dispose();
            button.Text = label;
            other.Enabled = true;
            _progress.Value = 0;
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
