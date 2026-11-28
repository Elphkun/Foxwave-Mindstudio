# Mind Studio

A modern take on Brain Sound Studio. It entrains music you choose by pulsing it at a brainwave rate that changes over time. You can also add binaural, monaural or isochronic tones that follow the same beat program. Then you export the result as WAV or MP3.

## Run it in Visual Studio Community

1. In the Visual Studio Installer, make sure the **.NET desktop development** workload is installed.
2. Open `MindStudio.sln`.
3. Press **F5**. NuGet downloads NAudio automatically on the first build.

You need Windows 10 or 11, because the app uses Windows' own codecs to read MP3/M4A and write MP3.

## Using it

1. Build a **playlist** in the Music panel: **Add…** (pick several files at once) or drop files from Explorer onto it, then drag songs up and down the list (or use **▲ Up / ▼ Down**) to order them, **Remove** (or Delete) and **Clear**. Select one song to set, under the list, how much to **skip at its start**, how much to **cut from its end**, and its **level** in dB. MP3, WAV, FLAC and M4A all work, and songs at different sample rates are converted to the first song's rate. The songs play back to back, overlapping by the **crossfade** (3 seconds by default, 0 for a straight join with a tiny fade), and the panel shows each song's length and where it starts. Files that can't be read (or are copy-protected) are skipped with a note. Leave the playlist empty for tones only, with the length in minutes at the top.
2. Pick a **preset**, or shape the **beat program** yourself. Click to add a point, drag to move it, double-click it to type an exact rate (0.5–40 Hz) and time, and right-click to delete it. The time box takes 90, 1:30 or 1:02:03.5 and keeps the point between its neighbours (Tab switches boxes, Up/Down step the rate by 0.5 Hz or the time by 1 s, Shift+Up/Down by 10 s; Enter applies, Esc cancels). For long sessions, the mouse wheel zooms the time axis around the cursor (down to 10 seconds), Shift+wheel or the scroll bar under the graph scrolls, and Home or double-clicking the time axis shows the whole session again; while zoomed in, the view pages along when the playhead runs off its edge. Ctrl+Z undoes and Ctrl+Y (or Ctrl+Shift+Z) redoes these edits. The beat rate glides between points. Dashed lines mark where each song starts. When songs are added, removed, reordered or the crossfade changes, the whole program stretches to the new length (and its undo history with it), so the shape of the session stays the same. The coloured bands show delta, theta, alpha, SMR, beta and gamma.
3. Choose how the music gets entrained:
   - **Volume pulse:** loudness dips once per beat. This is the strongest method.
   - **Brightness pulse:** a filter opens and closes once per beat. It's gentler.
   - **Only pulse one frequency band** (on by default): the volume and left-right pulses touch only 200–700 Hz of the music and leave the rest untouched. Mind WorkStation did the same with its "frequency band selector", and it sounds far subtler than pulsing the whole mix. Raise the top of the band if a track has little bass.
   - **Left-right pulse:** the ears alternate. Use headphones for this one.
   - **Pitch panning:** the pitch rises slightly in one ear while it falls in the other, swapping on every beat. It makes a binaural-style beat out of the music itself. Use headphones, and keep strength around 50% for music, since higher settings start to warble.
   - **Strength** sets how deep the pulse goes. **Smooth ↔ sharp** sets its shape, from a soft wave to a crisp on/off.
4. You can switch on one or two **tone layers**. **Pitch** is the tone you hear, and the beat program sets the pulse. Binaural needs headphones.
5. **Play** starts listening straight away (the button turns into **Pause**, and **Space** does the same unless you're typing in a box; **Stop** goes back to the start): the sound is made as it plays, so there's nothing to render first, and any change you make while it plays is heard within a fraction of a second. Drag the position bar, or click or drag along the time axis under the graph, to jump anywhere (while stopped, that sets where Play will start); the beat stays in step. The label on the playhead shows the song you're hearing. Changes glide in over about 20 ms, so nothing clicks, and editing the playlist while it plays crosses over to the new one at the same moment without stopping. Tick **Hear original** to compare with the untouched music.
6. **Export WAV…** or **Export MP3…** saves the result. The whole playlist becomes one file. MP3 export uses 320 kbps constant bit rate (at 48 kHz if the playlist's rate is something other than 44.1 or 48 kHz). Export streams the session straight to the file (many times faster than real time), so even very long sessions use little memory; click the button again to cancel. A gentle peak limiter keeps everything under -1 dBFS, and the status line says if it had to step in.
7. **Open session…** also opens Mind WorkStation `.mws` files, such as the ones in MWS's "Default Sessions" folder. It brings in the beat program, the tones, the band limit and the pulse strengths. MWS sessions don't include their sound beds, so add your own music for them. A playlist you already have stays loaded, and the program is stretched to fit it. A short note lists anything that couldn't be carried over, such as light tracks or a different program in each ear.
8. If the folder `_private\Default Sessions` (git-ignored) holds .mws sessions, their beat programs also show up in the preset list, named "MWS: …". To use another folder, set the environment variable `MINDSTUDIO_MWS_DIR`.
9. **Save session…** writes a `.mindsession` file. It's readable JSON holding every setting and the playlist (each song's path, plus the path relative to the session file, so moving the folder keeps working; per-song trim and level can be set there too). If a song has moved when you open a session, you're asked to locate it; skip it to leave it out. Older single-song sessions open as a playlist of one. The title bar shows `*` when there are unsaved changes, and Mind Studio offers to save them before closing, opening another session or starting a **New session**.
10. Mind Studio remembers its window position and size and the folders you last used for music, sessions and exports (in `%LOCALAPPDATA%\MindStudio\settings.json`). If something unexpected goes wrong, it shows a message and carries on instead of closing, and writes the details to `%LOCALAPPDATA%\MindStudio\logs`. (When you run from Visual Studio with F5, the debugger still stops on the error first; Ctrl+F5 runs without it.)

## How the code is laid out

| Project | What it holds |
| --- | --- |
| `MindStudio.Engine` | The audio math only: beat program, presets, the streaming renderer, the limiter, session file. It has no Windows dependencies. |
| `MindStudio.App` | The WinForms window, the beat-program graph, file loading, playback and export (NAudio). |
| `tests/MindStudio.Engine.Tests` | Fast xUnit checks of the engine on synthetic audio: the stream matches the original renderer exactly, seeking stays in step, live edits don't click, the limiter holds its ceiling, playlist joins and seeks, sessions and the `.mws` importer. Run them from **Test Explorer** in Visual Studio, or `dotnet test`. |

The core is `EntrainmentStream` in `src/MindStudio.Engine/EntrainmentStream.cs`. It pulls audio a block at a time from a source (the playlist decoded and joined on the fly by `ChainedSource` in `Playlist.cs`, or silence for tones only), keeps every filter, delay line and oscillator running between blocks, and picks up new settings at the start of the next block. A single phase counter advances by `beatHz / sampleRate` on every sample, which keeps the pulses smooth while the beat rate glides; every effect and tone reads the same counter. When you jump to a new position, `BeatProgram.CyclesUntil` works out exactly where that counter would be, so the rhythm stays in step. Playback and export both use the stream, so no song is ever held in memory as a whole. `Renderer.Render` still renders a whole buffer in one go (used for tests).

## Starting values

- With the band limit on, a volume pulse at 60–80% is clear but still sounds natural. With the band limit off, 30–50% is plenty.
- Tones work well at -28 to -36 dB under music, with a pitch of 150–300 Hz.
- A 30-second ease-in avoids a sudden start.

These effects are for relaxation and experimentation. Research on brainwave entrainment is mixed, and none of this is medical advice. Avoid sharp pulsing, especially with flashing visuals, if you have a seizure disorder.
