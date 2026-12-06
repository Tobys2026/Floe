# Floe

<img src="src/AppAudioClipper/Assets/Floe-256.png" width="96" alt="Floe icon" />

**Floe** (formerly AppAudioClipper) is a high-performance Windows desktop application that captures isolated audio streams directly from a user-selected application via Windows Core Audio (WASAPI Process Loopback). It monitors the audio stream in real time, computes signal levels (RMS and dBFS), and automatically splits recordings into clean `.wav` clips whenever a silence gap ($\ge 2.0\text{ seconds}$) is detected.

---

## Features

- **Per-Application Audio Loopback:** Captures audio from a specific running application using Windows 10/11 `ActivateAudioInterfaceAsync` (`AUDIOCLIENT_PROCESS_LOOPBACK_PARAMS`). Audio from other applications or system sounds is excluded.
- **Process & Audio Session Discovery:** Automatically enumerates running applications and prioritizes those currently playing sound.
- **Real-Time VU Meter & Threshold Marker:** Live dBFS level meter with a visual indicator showing the configurable silence threshold.
- **Dynamic State Indicator:** Real-time status badge (`WAITING FOR AUDIO`, `RECORDING CLIP #N`, `SILENCE DETECTED`).
- **Zero Transient Clipping (200ms Pre-Roll):** Circular ring buffer ensures the initial transient attack of sounds is never clipped.
- **Reverb Tail Preservation & Auto-Trimming:** Retains 200ms of natural decay while automatically trimming the trailing 1800ms of silence on split.
- **Micro-Click Filtering:** Discards clicks and pops where the signal is above the threshold for under 300ms (measured on the signal itself, not on the padded clip).
- **Song-Aware Splitting & Naming:** Follows the app's Windows media session (Spotify, YouTube in Chrome/Edge, etc.) to split on every track change - even with no silence between songs - and name clips "Artist - Title". While a track is known, plain silence needs 10 s to split, so quiet passages don't chop songs. Clips that start or end mid-song are marked "(partial)".
- **Crash Safety:** Warns before closing or starting a new session with unexported clips, never deletes the previous session until the new capture is live, and offers to recover clips left behind by a crash (clips that were already exported aren't offered again). Only one copy of the app runs at a time; launching it again brings the open window to the front. If the disk fills up mid-recording, the audio captured so far is kept as a clip and the session stops cleanly.
- **Remembers Your Settings:** Silence threshold, silence length, song detection, name prefix and export folder are saved to `%LocalAppData%\AppAudioClipper\settings.json`.
- **Dropout Detection:** Warns when WASAPI reports discontinuities or the processing queue had to drop audio.
- **Post-Session Batch Review & Rapid Auditioning:**
  - Audition captured clips immediately with built-in playback.
  - Mini-waveform visual preview and duration badge for each clip.
  - Inline custom filename editor.
  - Rapid keyboard-driven workflow: Press `Enter` or `Down Arrow` to commit name, jump to the next clip, and automatically audition it.
  - "Prefix All" quick tool (e.g. `VO_Line_` -> `VO_Line_001`, `VO_Line_002`...).
- **Batch WAV Exporter:** Sanitizes illegal OS filename characters, resolves duplicate name collisions (`clip.wav`, `clip_1.wav`), and cleans up temporary session directories.

---

## Architecture

- **Producer Thread:** High-priority real-time audio thread waiting on WASAPI event callbacks, streaming raw PCM frames into a lock-free buffer.
- **Consumer Thread:** Computes RMS & dBFS, executes the 3-state DSP silence detection machine (`IDLE`, `RECORDING`, `SILENCE_WATCH`), and manages WAV streaming.
- **UI Thread:** Modern WPF Fluent interface built with `WPF-UI` and `CommunityToolkit.Mvvm`.

---

## Build & Run

### Prerequisites
- Windows 10 (Build 20348+) or Windows 11
- .NET 10 SDK (the project targets net10.0-windows10.0.22621.0; see the pinned WindowsSdkPackageVersion in the .csproj files if restoring offline)

### Building the Application
```bash
dotnet build src/AppAudioClipper/AppAudioClipper.csproj
```

### Running the Application
```bash
dotnet run --project src/AppAudioClipper/AppAudioClipper.csproj
```
Or double-click `launch.bat`, which starts the latest build (`Floe.exe`).

### Icon
The app icon is drawn from code so it can be tweaked and regenerated:
```bash
powershell -NoProfile -ExecutionPolicy Bypass -File tools/make-icon.ps1
```
It writes `src/AppAudioClipper/Assets/Floe.ico` (16–256 px) and a 256 px PNG preview. The header logo in `MainWindow.xaml` uses the same geometry, so update both together.

Internal folders keep the original name (`%LocalAppData%\AppAudioClipper`, `%TEMP%\AppAudioClipper`) so existing settings and crash recovery carry over.

### Running Automated Verification Tests
```bash
dotnet run --project tests/AppAudioClipper.Runner/AppAudioClipper.Runner.csproj
```
