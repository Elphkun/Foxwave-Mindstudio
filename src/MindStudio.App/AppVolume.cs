using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;

namespace MindStudio.App;

/// <summary>
/// This app's own volume, the same one as its slider in the Windows Volume Mixer.
///
/// Windows gives every program that plays sound an "audio session" on the speakers it plays through, and the
/// mixer's per-app slider is that session's volume. It is separate from the master volume: turning this down only
/// makes this app quieter. Windows applies it after our audio leaves the app, so it never changes the samples, and
/// exported files are not affected at all. Windows also remembers it between runs.
///
/// Both sides stay in step: setting <see cref="Volume"/> moves the mixer's slider, and moving the mixer's slider
/// raises <see cref="Changed"/>. If the default speakers change (headphones plugged in, say), it follows them,
/// because that is where playback goes too.
///
/// Create it on the UI thread. Windows reports changes on its own threads; they are passed back to the UI thread
/// before <see cref="Changed"/> is raised, and all calls into Windows happen on the UI thread.
/// </summary>
internal sealed class AppVolume : IDisposable
{
    private readonly SynchronizationContext? _ui;
    private MMDeviceEnumerator? _enumerator;
    private readonly DeviceWatcher _deviceWatcher;
    private readonly SessionWatcher _sessionWatcher;
    private MMDevice? _device;
    private AudioSessionManager? _manager;
    private AudioSessionControl? _session;
    private SimpleAudioVolume? _volume;
    private int _changePosted;  // a change is already on its way to the UI thread
    private bool _disposed;

    public AppVolume()
    {
        _ui = SynchronizationContext.Current;
        _deviceWatcher = new DeviceWatcher(this);
        _sessionWatcher = new SessionWatcher(this);
        try
        {
            _enumerator = new MMDeviceEnumerator();
            _enumerator.RegisterEndpointNotificationCallback(_deviceWatcher);
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException or NotSupportedException)
        {
            AppLog.Error(ex, "Couldn't reach Windows' audio devices for the app volume.");
            _enumerator = null;
        }
        Bind();
    }

    /// <summary>Raised on the UI thread when the volume or mute changes, from the mixer, from here, or because the
    /// speakers changed. Read <see cref="Volume"/> and <see cref="Muted"/> for the new state.</summary>
    public event EventHandler? Changed;

    /// <summary>False when there are no speakers to control (none plugged in, or the audio service is off).</summary>
    public bool Available => _volume != null;

    /// <summary>0 (silent) to 1 (full). Setting it also unmutes, because moving a volume slider means "I want to hear this".</summary>
    public float Volume
    {
        get => Try(() => _volume?.Volume, 1f) ?? 1f;
        set
        {
            if (_volume == null) return;
            float v = Math.Clamp(value, 0f, 1f);
            Try(() => { _volume.Volume = v; if (_volume.Mute) _volume.Mute = false; return true; }, false);
        }
    }

    /// <summary>Muted from the mixer (or anywhere else in Windows).</summary>
    public bool Muted => Try(() => _volume?.Mute, false) ?? false;

    /// <summary>(Re)connects to this app's session on the current default speakers.</summary>
    private void Bind()
    {
        Unbind();
        if (_enumerator == null || _disposed) return;
        try
        {
            // waveOut playback goes to the default device for the "console" role (the one Sound settings calls the
            // default), and joins this process's default session, which is the one these calls return.
            // Asking for it creates it if nothing has played yet, so the slider works before the first Play.
            if (!_enumerator.HasDefaultAudioEndpoint(DataFlow.Render, Role.Console)) return;
            _device = _enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Console);
            _manager = _device.AudioSessionManager;
            _session = _manager.AudioSessionControl;
            _volume = _manager.SimpleAudioVolume;
            _session.RegisterEventClient(_sessionWatcher);
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException or NotSupportedException or UnauthorizedAccessException)
        {
            AppLog.Error(ex, "Couldn't connect the volume slider to Windows' mixer.");
            Unbind();
        }
    }

    private void Unbind()
    {
        try { _session?.UnRegisterEventClient(_sessionWatcher); } catch (Exception) { /* already gone */ }
        try { _session?.Dispose(); } catch (Exception) { }
        try { _volume?.Dispose(); } catch (Exception) { }
        try { _manager?.Dispose(); } catch (Exception) { }
        try { _device?.Dispose(); } catch (Exception) { }
        _session = null; _volume = null; _manager = null; _device = null;
    }

    /// <summary>Called from Windows' threads. Passes the news to the UI thread; several in a row collapse into one.</summary>
    private void PostChanged(bool rebind)
    {
        if (rebind)
        {
            Post(() => { Bind(); RaiseChanged(); });
            return;
        }
        if (Interlocked.Exchange(ref _changePosted, 1) == 1) return;
        Post(() => { Volatile.Write(ref _changePosted, 0); RaiseChanged(); });
    }

    private void Post(Action action)
    {
        void Run() { if (!_disposed) action(); }
        if (_ui != null) _ui.Post(_ => Run(), null);
        else Run();
    }

    // The handler reads the current volume rather than the value in the notice, so notices that arrive late
    // (for instance while the in-app slider is being dragged) never pull the slider back to an older position.
    private void RaiseChanged() => Changed?.Invoke(this, EventArgs.Empty);

    private T Try<T>(Func<T> read, T fallback)
    {
        try { return read(); }
        catch (Exception ex) when (ex is COMException or InvalidCastException)
        {
            // The speakers went away under us; a device-change notice will reconnect.
            return fallback;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Unbind();
        try { _enumerator?.UnregisterEndpointNotificationCallback(_deviceWatcher); } catch (Exception) { }
        try { _enumerator?.Dispose(); } catch (Exception) { }
        _enumerator = null;
    }

    /// <summary>Hears about the default speakers changing.</summary>
    private sealed class DeviceWatcher : IMMNotificationClient
    {
        private readonly AppVolume _owner;
        public DeviceWatcher(AppVolume owner) => _owner = owner;

        public void OnDefaultDeviceChanged(DataFlow flow, Role role, string defaultDeviceId)
        {
            if (flow == DataFlow.Render && role == Role.Console) _owner.PostChanged(rebind: true);
        }

        public void OnDeviceStateChanged(string deviceId, DeviceState newState) { }
        public void OnDeviceAdded(string pwstrDeviceId) { }
        public void OnDeviceRemoved(string deviceId) { }
        public void OnPropertyValueChanged(string pwstrDeviceId, PropertyKey key) { }
    }

    /// <summary>Hears about this app's session changing: the mixer slider, mute, or the session going away.</summary>
    private sealed class SessionWatcher : IAudioSessionEventsHandler
    {
        private readonly AppVolume _owner;
        public SessionWatcher(AppVolume owner) => _owner = owner;

        public void OnVolumeChanged(float volume, bool isMuted) => _owner.PostChanged(rebind: false);
        public void OnSessionDisconnected(AudioSessionDisconnectReason disconnectReason) => _owner.PostChanged(rebind: true);

        public void OnDisplayNameChanged(string displayName) { }
        public void OnIconPathChanged(string iconPath) { }
        public void OnChannelVolumeChanged(uint channelCount, IntPtr newVolumes, uint channelIndex) { }
        public void OnGroupingParamChanged(ref Guid groupingId) { }
        public void OnStateChanged(AudioSessionState state) { }
    }
}
