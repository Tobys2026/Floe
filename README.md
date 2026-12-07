# Floe

<img src="src/AppAudioClipper/Assets/Floe-256.png" width="96" alt="Floe icon" />

Floe records the sound of **one Windows app** and cuts it into separate clips for you. Notifications and other apps stay out of the recording.

## What it's good at

- **Recording one app only:** a browser, a game, a music player or a call.
- **Splitting as it goes:** a pause in the sound starts a new clip, without cutting off the start or the tail.
- **Songs:** with players that share track info with Windows (Spotify, YouTube in Chrome or Edge), it splits on each track change and names clips "Artist - Title".
- **Getting through many clips fast:** play, rename, trim, split, merge and export in one place, with undo.
- **Not losing work:** it warns about unexported clips and offers to recover them after a crash.

## Install

You need Windows 11 (Windows 10 version 2004 or later may work, but is untested) and the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0).

There is no ready-made download yet, so build the installer yourself:

```powershell
git clone https://github.com/Oera2026/Floe.git
cd Floe
powershell -NoProfile -ExecutionPolicy Bypass -File tools/publish.ps1
```

Then run `publish/Floe-<version>-x64.msi`. The installer is unsigned, so Windows SmartScreen may warn you.

To try it without installing:

```powershell
dotnet run --project src/AppAudioClipper/AppAudioClipper.csproj
```

## How to use it

1. **Pick the app** to record from the list. Apps playing sound are marked "Playing".
2. **Choose a preset:** *Voice* (short gaps) or *Music* (longer gaps, split by song).
3. **Press record** and play your audio. Press stop when done.
4. **Open Review** to listen, rename and edit your clips.
5. **Tick the clips** you want, choose WAV, FLAC or MP3, and press export.

If clips split in the wrong places, press **Test levels** and adjust the silence threshold, or change the gap length under **Settings**.

### Shortcuts

| Keys | Action |
| --- | --- |
| `Ctrl+Shift+F9` | Start or stop recording (works from any app) |
| `Ctrl+Shift+F10` | Split the clip now (works from any app) |
| `Ctrl+Space` | Play or stop the selected clip |
| `Enter` or `Down` | While renaming: save and play the next clip |
| `[` and `]` | Trim the start or end at the playhead |
| `Ctrl+Delete` | Delete the clip |
| `Ctrl+Z` | Undo |
| `Ctrl+E` | Export |
| `F1` | Help and all shortcuts |

## For developers

```powershell
dotnet run --project tests/AppAudioClipper.Runner/AppAudioClipper.Runner.csproj   # tests
powershell -NoProfile -ExecutionPolicy Bypass -File tools/make-icon.ps1           # regenerate the icon
```

- Bump `<Version>` in the app's `.csproj` for each release.
- Set `FLOE_CERT_THUMBPRINT` to sign the build.
- Before selling, fill in the `[BRACKETED]` items in `legal/` and have them reviewed.
- Internal folders still use the old name, `AppAudioClipper`.
