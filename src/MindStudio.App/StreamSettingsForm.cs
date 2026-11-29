namespace MindStudio.App;

/// <summary>Stream settings: the saved listen key, how much to buffer, and the list of recent stations.</summary>
internal sealed class StreamSettingsForm : Form
{
    private readonly AppSettings _prefs;
    private readonly TextBox _key = new() { Width = 300, UseSystemPasswordChar = true };
    private readonly CheckBox _showKey = new() { Text = "Show", AutoSize = true, Padding = new Padding(6, 3, 0, 0) };
    private readonly NumericUpDown _buffer = new() { Minimum = 1, Maximum = 10, DecimalPlaces = 1, Increment = 0.5m, Width = 60 };
    private readonly ListBox _recent = new() { Width = 420, Height = 140, SelectionMode = SelectionMode.MultiExtended };
    private readonly List<RecentStation> _stations;

    public StreamSettingsForm(AppSettings prefs)
    {
        _prefs = prefs;
        _stations = prefs.RecentStations.ToList();
        Text = "Stream settings";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.CenterParent;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Font = new Font("Segoe UI", 9f);
        Padding = new Padding(12);

        _key.Text = StreamKeyStore.Load(prefs) ?? "";
        _showKey.CheckedChanged += (_, _) => _key.UseSystemPasswordChar = !_showKey.Checked;
        _buffer.Value = (decimal)Math.Clamp(prefs.LiveBufferSec, 1, 10);
        foreach (var s in _stations) _recent.Items.Add(s);

        var forgetKey = new Button { Text = "Forget key", AutoSize = true };
        forgetKey.Click += (_, _) => _key.Text = "";
        var remove = new Button { Text = "Remove", AutoSize = true };
        remove.Click += (_, _) =>
        {
            foreach (var s in _recent.SelectedItems.Cast<RecentStation>().ToList()) { _stations.Remove(s); _recent.Items.Remove(s); }
        };
        var ok = new Button { Text = "OK", AutoSize = true, DialogResult = DialogResult.OK };
        var cancel = new Button { Text = "Cancel", AutoSize = true, DialogResult = DialogResult.Cancel };
        ok.Click += (_, _) =>
        {
            try { SaveAndClose(); }
            catch (Exception ex)
            {
                AppLog.Error(ex, "Saving stream settings");
                MessageBox.Show(this, $"Couldn't save the stream settings.\n\n{ex.Message}", "Mind Studio", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                DialogResult = DialogResult.None;
            }
        };
        AcceptButton = ok;
        CancelButton = cancel;

        Label Note(string text) => new()
        {
            Text = text, AutoSize = true, MaximumSize = new Size(440, 0), ForeColor = SystemColors.GrayText, Margin = new Padding(3, 0, 3, 10),
        };
        FlowLayoutPanel Row(params Control[] c)
        {
            var r = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0) };
            r.Controls.AddRange(c);
            return r;
        }

        var stack = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, WrapContents = false, Dock = DockStyle.Fill };
        stack.Controls.AddRange(new Control[]
        {
            new Label { Text = "Listen key", AutoSize = true, Font = new Font(Font, FontStyle.Bold) },
            Row(_key, _showKey, forgetKey),
            Note("Paste a link with its key in the Live stream box and the key is taken out and saved here by itself. It's kept encrypted for your Windows account in %LOCALAPPDATA%\\MindStudio, never in a session file or the project folder. In the box, the link shows {key} where it goes."),
            new Label { Text = "Buffer", AutoSize = true, Font = new Font(Font, FontStyle.Bold) },
            Row(new Label { Text = "Seconds to buffer before playing:", AutoSize = true, Padding = new Padding(0, 6, 0, 0) }, _buffer),
            Note("More rides out a shaky connection; less starts sooner. Takes effect the next time you press Play."),
            new Label { Text = "Recent stations", AutoSize = true, Font = new Font(Font, FontStyle.Bold) },
            _recent,
            Row(remove),
            Row(new Label { Width = 260 }, ok, cancel),
        });
        Controls.Add(stack);
    }

    private void SaveAndClose()
    {
        _prefs.LiveBufferSec = (double)_buffer.Value;
        _prefs.RecentStations = _stations;
        StreamKeyStore.Save(_prefs, _key.Text); // also writes the settings file
    }
}
