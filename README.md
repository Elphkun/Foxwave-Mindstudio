# Mind Studio

> **Working name.** "Mind Studio" is a placeholder; the app will get its own name before a 1.0 release.

Mind Studio is a free Windows app for **brainwave entrainment in music**. You pick your own songs (or an internet radio stream), draw a *beat program* that says how fast a gentle pulse should run over time, and Mind Studio weaves that pulse into the music as it plays. You can also add binaural, monaural or isochronic tones underneath. Listen live, or export the finished session as a WAV or MP3 file.

It is an independent, from-scratch take on the idea behind older "brain sound" studio apps that are no longer available.

---

## ⚠️ Health and safety: please read first

**Do not use Mind Studio if you have epilepsy, a history of seizures, or photosensitivity, unless your doctor has said it is safe for you.**

Mind Studio works by making sound pulse rhythmically, usually somewhere between 1 and 40 times a second. Rhythmic stimulation in this range can, in rare cases, trigger seizures in people who are prone to them, including people who have never had a seizure before. The risk is higher when the pulsing is sharp, when it is loud, and especially when it is combined with flashing or flickering light, such as light-and-sound glasses, strobes, music visualizers, or flashing video. Mind Studio itself shows no flashing visuals, but files you export can be played alongside them. Please don't do that.

Stop listening right away and see a doctor if you notice any of these: dizziness, a strange feeling or aura, twitching, confusion, loss of awareness, nausea, a headache, or an unusual change in mood.

Please also:

- **Never listen while driving, cycling, operating machinery, or doing anything that needs your full attention.** Sessions are designed to relax you or change your alertness, and some aim for drowsiness or sleep.
- **Talk to a doctor first** if you are pregnant, have a heart condition or a pacemaker, have a psychiatric or neurological condition, take medication that affects the brain, or are under 18.
- **Keep the volume moderate**, especially with headphones. Long sessions at high volume can damage your hearing.
- **Don't combine** sessions with alcohol or recreational drugs.

**This is not medical advice and Mind Studio is not a medical device.** It is not intended to diagnose, treat, cure or prevent any condition. Scientific research on brainwave entrainment is mixed, and the effects described here are what the technique *aims* for, not promises. Use it for relaxation and experimentation, at your own risk. The software is provided as is, without any warranty.

---

## What it does

### Entrain your own music

- **Playlist.** Add MP3, WAV, FLAC or M4A files (or drop them in from Explorer), put them in order, and they play back to back with a crossfade (3 seconds by default). For each song you can skip some of the start, cut some of the end, and adjust its level. Leave the playlist empty to hear tones on their own.
- **Ways to pulse the music.** Turn on one or more:
  - **Volume pulse:** the loudness dips once per beat. This is the strongest and most common method.
  - **Brightness pulse:** a filter opens and closes once per beat, so the sound gets brighter and duller. It's gentler.
  - **Left-right pulse:** the pulse alternates between your ears. Use headphones.
  - **Pitch panning:** the pitch rises slightly in one ear while it falls in the other, swapping every beat. This makes a binaural-style beat out of the music itself. Use headphones.
- **Only pulse one frequency band** (on by default). The volume and left-right pulses touch only one slice of the music (200 to 700 Hz to start with) and leave everything else alone. This sounds far more natural than pulsing the whole mix.
- **Strength and shape.** Each effect has a strength, and a "smooth to sharp" control that goes from a soft wave to a crisp on/off.

### Add tones (optional)

Up to two tone layers that follow the same beat program:

- **Binaural:** a slightly different pitch in each ear, so the beat is heard "inside your head". Needs headphones.
- **Monaural:** two close pitches mixed together, so the beat is in the sound itself.
- **Isochronic:** one pitch switching on and off at the beat rate.

You set the pitch you hear and how loud the tone is.

### Shape the session with a beat program

The beat program is a graph of beat rate (0.5 to 40 Hz) over time. The rate glides smoothly from one point to the next. Coloured bands on the graph show the usual brainwave ranges: delta, theta, alpha, SMR, beta and gamma.

- Start from a **preset**: Relax (alpha), Meditate (theta), Sleep (delta), Focus (SMR), Energize (beta), Wake up (theta to beta), or Steady 10 Hz. Presets stretch to fit however long your music is.
- Or draw your own: click to add a point, drag to move it, double-click to type an exact rate and time, right-click to delete. Ctrl+Z and Ctrl+Y undo and redo.
- For long sessions, the mouse wheel zooms in on the time axis, and Shift+wheel or the scroll bar moves along it. Home shows the whole session again.
- When the playlist changes length, the whole program stretches to match, so its shape stays the same.
- An **ease-in** (30 seconds by default) and **ease-out** (10 seconds) fade the effects in and out so nothing starts or stops abruptly.

### Listen and export

- **Play** starts straight away; there is nothing to render first. Changes you make while it plays are heard within a fraction of a second, without clicks. Space pauses and resumes. Click the time axis or drag the position bar to jump anywhere.
- **Hear original** lets you compare with the untouched music.
- **Export WAV…** or **Export MP3…** (320 kbps) saves the whole playlist as one file, much faster than real time. A gentle limiter keeps the result from clipping.

### Live internet radio

Tick **Live stream** and paste a station's link (a `.pls` or `.m3u` playlist link, or a direct stream link). MP3 and AAC streams both work. Mind Studio entrains the stream as it plays.

- Live mode is for listening only; it doesn't export.
- You set how long the program runs, and choose what happens when it ends: **hold the last beat**, **fade out the entrainment** (the music keeps playing), or **stop playback**. **End now** finishes early.
- It reconnects by itself if the stream drops, and shows the station's "now playing" title when the station sends one.
- **Stream settings…** sets how many seconds to buffer and manages your list of recent stations.
- **Private links stay private.** If a link contains a personal listen key, Mind Studio splits the key off, stores it encrypted for your Windows user account only, and puts a `{key}` placeholder in its place. The key is never written to session files or logs.

### Sessions

- **Save session…** writes a `.mindsession` file. It is plain, readable JSON with every setting and the playlist. Songs are found again even if you move the whole folder.
- **Open session…** opens `.mindsession` files, and can also import session files in the old Mind WorkStation `.mws` format if you own some (see below).
- Mind Studio remembers its window size and your last-used folders, and offers to save unsaved changes before closing.

### Optional: your own Mind WorkStation sessions

Mind Studio does **not** include any Mind WorkStation material. If you already own `.mws` session files, you can use them:

- **Open session…** imports a `.mws` file's beat program, tones, band limit and pulse strengths. The original sound files aren't stored inside `.mws` files, so add your own music. A short note lists anything that couldn't be carried over.
- To have your `.mws` sessions appear in the preset list (named "MWS: …"), put them in a folder and either set the environment variable `MINDSTUDIO_MWS_DIR` to that folder, or name the folder `_private\Default Sessions` and place it in the folder that contains the app or any folder above it. Only files directly inside that folder are read. If neither exists, nothing extra is loaded.

---

## Requirements

- Windows 10 or 11 (Mind Studio uses Windows' built-in codecs to read MP3, M4A and AAC and to write MP3).
- To build it: the .NET 8 SDK, or Visual Studio 2022 or later with the **.NET desktop development** workload. The free Community edition is fine.

## Build and run

**Visual Studio**

1. Open `MindStudio.sln`.
2. Make sure **MindStudio.App** is the startup project (right-click it, then **Set as Startup Project**).
3. Press **F5**. NuGet packages download automatically on the first build.

**Command line**

```
dotnet build MindStudio.sln
dotnet run --project src/MindStudio.App
dotnet test
```

The tests use only synthetic audio generated in code, so they need no music files.

## Starting values

- With the band limit on, a volume pulse at 60 to 80% is clear but still sounds natural. With the band limit off, 30 to 50% is plenty.
- Tones sit nicely about 28 to 36 dB under the music, with a pitch of 150 to 300 Hz.
- Keep pitch panning around 50% for music; higher settings start to warble.
- Smoother pulse shapes are easier on the ear than sharp ones. If you are unsure, start gentle.

## How the code is laid out

| Folder | What it holds |
| --- | --- |
| `src/MindStudio.Engine` | The audio math: beat program, presets, the streaming renderer, the limiter, playlists, live-stream parsing, the session format and the `.mws` importer. No Windows dependencies. |
| `src/MindStudio.App` | The Windows app: the main window, the beat-program graph, reading and writing audio files, playback, export, and the live-stream reader (MP3 and AAC). Uses [NAudio](https://github.com/naudio/NAudio). |
| `tests/MindStudio.Engine.Tests` | Fast xUnit tests of the engine. |

The heart of it is `EntrainmentStream` (`src/MindStudio.Engine/EntrainmentStream.cs`). It pulls audio a block at a time from the playlist or the live stream, applies the pulses and tones, and hands the result to playback or export. One phase counter drives every effect, so all of them stay in step while the beat rate glides, and jumping to a new position puts the rhythm exactly where it would have been.

## Data the app keeps

Everything stays on your computer, in `%LOCALAPPDATA%\MindStudio`:

- `settings.json`: window position, recent folders, recent stations, and (encrypted) a stream listen key if you gave one.
- `logs\`: details of any unexpected error, to help with troubleshooting. Listen keys are removed from logs.

## Acknowledgements

Inspired by the brainwave-entrainment studio software of the 2000s, which is no longer sold or supported. Mind Studio shares no code or content with it and is not affiliated with its makers. Mind WorkStation is a trademark of its respective owner and is named here only to describe file compatibility.
