# CLAUDE.md

Guidance for Claude (and other AI assistants) working in this repository.

## What this is

Mind Studio is a Windows desktop app (C#, .NET 8, WinForms) that entrains music with a time-varying "beat program": volume, filter, left-right and pitch-pan pulses, plus optional binaural, monaural and isochronic tones. Input is a playlist of local files or a live internet stream (MP3/AAC). Output is live playback or a WAV/MP3 export (export is playlist mode only). See `README.md` for the full feature list.

## Standing rules (from the owner, Reiji)

1. **Don't commit or push.** Reiji commits and pushes on their own. Leave changes in the working tree.
2. **No backups or ZIPs.** Don't create `backup-*` folders, `.zip` archives or copies of files "just in case". Git is the history.
3. **Never commit Transparent Corp / Mind WorkStation material.** That means `.mws` session files, the `.chm` manual, and anything under `_private/`. These are git-ignored; keep it that way, don't move them out, and don't paste their contents into source, tests, docs or commit messages. Tests must use synthetic audio and hand-written XML only. Don't describe that material as bundled or link to it from public docs.
4. **Never put a stream listen key in the repo**, in a `.mindsession` file, in logs, in test data, or in memory/notes. Links keep a `{key}` placeholder; the real key lives only DPAPI-encrypted in `%LOCALAPPDATA%\MindStudio\settings.json`.
5. **"Mind Studio" is a working name.** A unique name will be chosen later, so don't spread the name into new places unnecessarily (new namespaces, file names, URLs).
6. **Explain in plain language.** Reiji wants the mechanics explained simply, in full sentences. The same goes for UI text, status messages and README content: say what a control does in everyday words.

## Build, run, test

Requirements: Windows 10/11, .NET 8 SDK (Visual Studio 2022+ with the ".NET desktop development" workload; Reiji uses Visual Studio Community).

```
dotnet build MindStudio.sln
dotnet run --project src/MindStudio.App
dotnet test
```

- In Visual Studio, **MindStudio.App** must be the startup project.
- If Visual Studio is running the app, `dotnet build` fails with MSB3021 (the .exe is locked). To check that it compiles anyway, build to another folder: `dotnet build MindStudio.sln -o %TEMP%\ms-check`.
- If edits don't seem to be picked up, add `--no-incremental` (file timestamps have been seen running ahead of the clock).
- Build should stay at 0 warnings, and all tests should pass before you hand work back.

## Project layout

| Path | Contents |
| --- | --- |
| `MindStudio.sln` | Solution: App, Engine, Tests. |
| `src/MindStudio.Engine/` | Pure audio math, `net8.0`, **no Windows or NAudio dependencies**. |
| `  BeatProgram.cs` | Nodes (time, Hz), interpolation, `CyclesUntil` (phase at any time, for seeking), rescale/hold. |
| `  EntrainmentStream.cs` | The block-based real-time renderer used by both playback and export. Keeps filter/oscillator state across blocks; settings changes apply at the next block with a ~20 ms glide. |
| `  Renderer.cs` | Whole-buffer renderer (reference implementation, used by tests). |
| `  Settings.cs` | `EntrainmentSettings`: effects, band limit, tone layers, ease-in/out. Serialized into sessions. |
| `  Playlist.cs` | Playlist model and `ChainedSource` (decode + crossfade songs on the fly). |
| `  LiveStream.cs` | Stream link parsing and key splitting/redaction (`StreamLinks`), ICY metadata (`IcyStream`), `LiveSource` ring buffer with drift correction, ADTS reader. |
| `  PeakLimiter.cs` | Look-ahead limiter, -1 dBFS ceiling. |
| `  Session.cs` | `.mindsession` JSON (FormatVersion 2; format 1 still loads). |
| `  Presets.cs` | Built-in presets (node times are fractions of the length). |
| `  MwsImporter.cs` | Reads Mind WorkStation `.mws` XML into a session, and loads a folder of them as presets. |
| `  Streaming.cs` | `IStereoSource` and shared streaming types. |
| `src/MindStudio.App/` | WinForms app, `net8.0-windows`, NAudio 2.2.1. Assembly name `MindStudio`. |
| `  MainForm.cs` | The main window: layout, playlist, presets, effects, play/export, live mode, session open/save. |
| `  BeatProgramEditor.cs` | The beat-program graph control (edit, zoom, undo/redo). |
| `  AudioIO.cs` | File decoding (Media Foundation), playback (`StreamPlayer`), WAV/MP3 export. |
| `  LiveStreamReader.cs`, `AacDecoder.cs` | HTTP stream reader with reconnect; MP3 (ACM) and AAC (Media Foundation) decoders. |
| `  StreamKeyStore.cs`, `StreamSettingsForm.cs` | DPAPI key storage; the Stream settings dialog. |
| `  AppSettings.cs`, `AppLog.cs`, `Program.cs` | `%LOCALAPPDATA%\MindStudio\settings.json`, logs (keys redacted), global error handling. |
| `tests/MindStudio.Engine.Tests/` | xUnit tests of the engine on synthetic signals. |
| `_private/` | **Git-ignored.** Reiji's local reference material. Never commit, never copy out of it. |

### Optional local `.mws` presets

At startup, `MainForm.LocalMwsPresets()` adds every `*.mws` directly inside one folder (not subfolders) to the preset list as "MWS: …". The folder is `MINDSTUDIO_MWS_DIR` if that environment variable is set; otherwise the first `_private\Default Sessions` found walking up from the app's own folder (`AppContext.BaseDirectory`). On a developer machine that resolves to the repo's git-ignored `_private\Default Sessions`. If nothing is found, no extra presets appear. This is optional, user-supplied material: keep it that way.

## Conventions

- **Keep the Engine Windows-free.** Anything that needs NAudio, Media Foundation, DPAPI or WinForms goes in the App project. New audio logic goes in the Engine with tests.
- **Stay in phase.** All effects and tones read the single beat-phase counter in `EntrainmentStream`. Seeking must use `BeatProgram.CyclesUntil`, never restart the counter.
- **No clicks.** Parameter changes glide; songs crossfade; live edits cross over without stopping. Keep it that way.
- **`LiveSource` must never return 0 frames** (it returns silence on underrun). A 0 read means "end of music" to the stream and player.
- **Sessions stay backward compatible.** Add new fields with sensible defaults; don't rename or remove existing ones. `Session.ToJson` strips any key from live links before writing.
- **Static field order matters** in `Presets` (`All` is declared after `Builtin` on purpose).
- **Comments explain why**, in plain sentences, like the existing code.
- **User-facing text is plain English**: short, friendly, no jargon without a hint of what it means.
- **Errors don't crash the app.** Catch, log with `AppLog`, and show a short, friendly message.
- `.gitignore` already excludes `_private/`, `*.mws`, `*.chm`, `backup-*/`, build output, `*.wav` and `*.mp3`. Don't weaken it.
