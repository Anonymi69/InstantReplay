# Instant Replay 1.6

[![Stars](https://img.shields.io/github/stars/ghostneverdies/InstantReplay?style=flat-square)](https://github.com/ghostneverdies/InstantReplay/stargazers)
[![Forks](https://img.shields.io/github/forks/ghostneverdies/InstantReplay?style=flat-square)](https://github.com/ghostneverdies/InstantReplay/forks)
[![Downloads](https://img.shields.io/github/downloads/ghostneverdies/InstantReplay/total?style=flat-square)](https://github.com/ghostneverdies/InstantReplay/releases)
[![Latest release](https://img.shields.io/github/v/release/ghostneverdies/InstantReplay?style=flat-square)](https://github.com/ghostneverdies/InstantReplay/releases/latest)


[![C# 47.58%](https://img.shields.io/static/v1?label=C%23&message=47.58%25&color=178600&style=flat-square)](https://api.github.com/repos/ghostneverdies/InstantReplay/languages)
[![JavaScript 1.84%](https://img.shields.io/static/v1?label=JavaScript&message=1.84%25&color=f1e05a&style=flat-square)](https://api.github.com/repos/ghostneverdies/InstantReplay/languages)
[![NSIS 0.99%](https://img.shields.io/static/v1?label=NSIS&message=0.99%25&color=8b5cf6&style=flat-square)](https://api.github.com/repos/ghostneverdies/InstantReplay/languages)
[![CSS 0.81%](https://img.shields.io/static/v1?label=CSS&message=0.81%25&color=563d7c&style=flat-square)](https://api.github.com/repos/ghostneverdies/InstantReplay/languages)
[![HTML 0.47%](https://img.shields.io/static/v1?label=HTML&message=0.47%25&color=e34c26&style=flat-square)](https://api.github.com/repos/ghostneverdies/InstantReplay/languages)


## Features

- Rolling disk-backed fragmented-MP4 replay buffer (30 / 60 / 120 seconds, bounded by a byte budget derived from the selected bitrate)
- Global save hotkey, default `Ctrl + Numpad *`, rebindable in Settings
- System audio for Whole Desktop; process audio for Game Capture; independently selectable microphone recording
- Maximum frame rate: 30, 60 or 120 FPS
- Quality presets: Low, Balanced, High
- Two replay targets: Whole Desktop and Game Capture, with offline game detection and custom executable rules
- Recording method: choose Windows Graphics Capture or DXGI Desktop Duplication for whole-desktop capture; Game Capture switches automatically between WGC and DXGI
- Clip notifications use the WPF-UI popup; nothing is injected into games
- Video encoding uses ScreenRecorderLib with H.264 or HEVC and hardware acceleration when available; AV1 preferences fall back to H.264
- MP4 output with AAC audio
- Gallery with thumbnails, inline playback, optional fullscreen, seeking, volume and "show in folder"
- Home page with a status/hotkey hero card, Save Replay / Start Replay actions, and live CPU and memory cards with sparkline history
- System tray icon, animated clip popup, warning notifications, close-to-tray, single instance
- Optional start with Windows (launches minimized to tray)
- Updates page with manual checks, automatic checks every 24 hours, and verified full-installer downloads from GitHub Releases
- Dark / light mode with a permanent Mica backdrop
- Warns when capture stops producing frames

## Requirements

- Windows 10 version 2004 (build 19041) or later, x64
- .NET Framework 4.8 (included with Windows 10 version 1903 and later)
- [Microsoft Edge WebView2 Runtime](https://developer.microsoft.com/en-us/microsoft-edge/webview2/) (required for both inline and fullscreen playback)

## Install

Run `InstantReplaySetup.exe`. The installer puts the whole app payload in `Program Files\Instant Replay\ship` and adds an `InstantReplay.lnk` launcher next to it, so the install folder holds only the launcher and the `ship` folder. Start Menu and optional desktop shortcuts launch the executable inside `ship\`. It registers start with Windows and does not download prerequisites. Installing over an existing copy replaces app files without opening the uninstaller; settings and saved replays are retained.

```
Program Files\Instant Replay\
├─ InstantReplay.lnk          (launcher for ship\InstantReplay.exe)
└─ ship\                      (entire publish output)
   ├─ InstantReplay.exe
   ├─ Uninstall.exe
   ├─ ScreenRecorderLib.dll
   ├─ assets\  mediaplayer\
   └─ WPF-UI / WebView2 / System.Text.Json assemblies
```

The uninstall entry in Settings > Apps points at `ship\Uninstall.exe`; it removes the launcher, the `ship` folder and the registry entries, and can optionally delete recordings.

Updating an older flat install (app files directly in the install folder) migrates it into `ship\` once and removes the old files from the root.

## Build

Requires Visual Studio (or Build Tools) with the **.NET desktop development** workload and the .NET Framework 4.8 targeting pack. No C++ or Rust toolchain is needed.

```
msbuild InstantReplay.csproj -restore -p:Configuration=Release -p:Platform=x64
```

ScreenRecorderLib is restored as a NuGet package. It provides H.264/HEVC capture, AAC audio and fragmented-MP4 output. The app keeps the recent fragments in a temporary file and saves clips by copying a keyframe-aligned suffix without re-encoding.

To package the app locally, install NSIS, publish into the directory used by the installer, and pass the version (the defaults are `1.6` / `1.6.0.0`):

```powershell
msbuild InstantReplay.csproj -restore -t:Publish -p:Configuration=Release -p:Platform=x64 -p:Version=1.6 -p:PublishDir=bin\publish\win-x64\
cd installer
& 'C:\Program Files (x86)\NSIS\makensis.exe' /DMyAppVersion=1.6 /DMyAppVersion4=1.6.0.0 installer.nsi
```

The publish output is the normal .NET Framework layout:

```
InstantReplay.exe, InstantReplay.exe.config, *.dll
ScreenRecorderLib.dll
assets\  mediaplayer\
```

This is the publish layout. The installer keeps it intact but nests it under `ship\` in the install root, which is why the app still finds every file relative to its own executable. The portable ZIP keeps the flat layout.

The source tree is grouped by responsibility, and small related types share one file (each file keeps a single namespace):

| Folder | Contents |
|---|---|
| `InstantReplay.GUI` | WPF-UI window and pages, shell (`TrayIcon`, `TaskbarBadge`, `ToastCenter`), controls and helpers (`TitleBarButtons`) |
| `InstantReplay.Core` | ScreenRecorderLib replay engine, fragmented-MP4 ring, capture target management and `GameDetector` |
| `InstantReplay.Models` | Settings and shared records/enums: `CaptureModels.cs`, `UpdateModels.cs`, `VideoSettings.cs`, `SaveReplayResult.cs`, `GameRule.cs` |
| `InstantReplay.Services` | Windows integration (`WindowsTheme` + `StartupManager`), updates, update install, audio device watching and window detection |
| `installer` | NSIS script, license terms and installer assets |

This creates `installer\InstantReplaySetup.exe`. The installer does not install .NET or WebView2 automatically.

## Releases

Releases are built on demand. Run the **Release** workflow manually from the Actions tab, or from the CLI:

```
gh workflow run release.yml -f version=1.6.0
```

Run it from the default branch, because the workflow creates the release tag `v<version>` at the commit it was dispatched on. Nothing runs automatically: tag pushes and published releases do not trigger the workflow.

The workflow publishes with MSBuild (`-t:Publish -p:Version=<version>`), verifies that `ScreenRecorderLib.dll` is present, builds the installer with the same version, and attaches two assets to the GitHub Release:

- `InstantReplay-<version>-win64-portable.zip` — the publish output
- `InstantReplaySetup.exe` — the installer, stamped with the same version (the in-app updater looks for exactly this asset name on the latest release)

Both files are also uploaded as workflow artifacts.

## Usage

1. Open the app. Replay buffering starts automatically; **Start Replay** starts it again after stopping.
2. Press the hotkey (or use **Save Replay**) to save the buffered footage.
3. Replays are saved as `replay_YYYYMMDD_HHMMSS\replay.mp4` in `Pictures\Instant Replay`, or in the save location you set.

Only one app instance owns the replay engine. Additional launches signal the running window and exit before creating another capture session. Startup handles rapid repeated launches and recovers an abandoned instance lock after a crash.

Gallery thumbnails are cached in `%TEMP%\thumbnails`. If Windows cannot supply a thumbnail, the app extracts a frame directly from the replay; unreadable cached thumbnails are regenerated.

Replay saves copy a keyframe-aligned suffix of the fragmented-MP4 buffer without re-encoding. The save runs on a background task, so the hotkey and UI stay responsive. Clips begin at the first keyframe at or after the requested point; if none is available, the engine falls back to the earliest keyframe rather than producing an undecodable file.

## Settings

The app checks for the WebView2 Runtime at startup. If it is missing, a persistent warning above the application pages links to Microsoft's download page. It has its own layout row and does not cover page content; it is hidden when WebView2 is installed. Capture and replay saving use ScreenRecorderLib independently of WebView2.

The scrollable Settings page puts replay target, video quality, audio and storage first. Encoder, capture method and logging are grouped under Advanced. Changes to recording settings take effect when applied, which restarts an active buffer. Returning to a page resets its scroll position.

Quality changes bitrate only. All encoder choices use the same maximum output bounds of **4K (3840 × 2160)**, preserve the source aspect ratio and do not upscale smaller sources. Auto no longer applies a hidden 900p limit. Actual 4K frame rates depend on encoder and system performance; the source must be 4K to produce 4K output. Presets use one shared mapping for UI labels and encoder parameters:

At 1920 × 1080 the targets are:

| FPS | Low | Balanced | High |
|---|---|---|---|
| 30 | 6 Mbps | 10 Mbps | 15 Mbps |
| 60 | 12 Mbps | 20 Mbps | 30 Mbps |
| 120 | 24 Mbps | 40 Mbps | 60 Mbps |

Other resolutions use the same table scaled by `clamp(width × height / (1920 × 1080), 0.35, 2.0)` and rounded to the nearest Mbps, so 4K tops out at twice the 1080p rate. This calculated target is used for both CBR and VBR; there is no manual bitrate setting.

These are bitrate targets, not fixed output file sizes; static scenes can use less data. The AVC/H.264 path internally requests more bits per second than the HEVC tiers shown here (about 18 / 28 / 40 Mbps at 60 fps for Low / Balanced / High) so quality stays comparable. Existing `Fast` and `Quality` settings remain compatible with Low and High. Quality does not change the selected encoder or frame-pacing behavior.

**buffer method** under Advanced is `Continuous` or `Segmented`. Continuous saves the requested replay window from the nearest usable keyframe and stamps the keyframe pre-roll at zero so the MP4 still ends at the selected duration. Segmented forces an IDR once per second, then attaches exactly the requested number of one-second segments in order on one MP4 timeline. Both methods cap the save to the selected number of seconds rather than adding a partial keyframe interval.

**Whole Desktop** captures the selected monitor and system audio. It bypasses all game detection, focus switching and automatic pausing.

**Show mouse cursor** enables or hides the recorded pointer for both WGC and DXGI. Apply changes to restart the buffer with the selected visibility. DXGI retains the last desktop image for cursor-only updates and composites the current pointer separately. The pointer is rendered as a GPU sprite from the current cursor bitmap, which preserves color, masked-color and monochrome cursors. Frames are scaled and converted on the GPU with the embedded compute-shader bytecode and read back through a staging ring one frame late, so mapping a frame never stalls the GPU.

WGC polls its frame pool at 1 ms resolution and uses the frames' own system-relative timestamps; DXGI uses the duplication present time. Frames with duplicate or out-of-order timestamps are dropped, and after a stall capture resumes from fresh source frames instead of generating catch-up frames. The FPS setting remains a ceiling: source rendering, system load, and encoder throughput determine actual delivery. Static or paused scenes are not padded with artificial duplicate frames.

**Game Capture** captures recognized games and apps added on the **Games** navigation page, which appears when this target is selected. Add an executable filename or browse to an `.exe`, give it a name, and optionally require a title keyword. Browsing stores the filename; the app never launches that executable. Built-in games are included automatically.

- Capture requires both a match in the built-in or custom games list and a visible, titled foreground window. Titles alone never authorize capture. Start armed and wait until both requirements are met.
- A second game opening in the background does not change the target.
- Focusing a different eligible window discards the old replay and starts a new buffer with that window's process audio, including its child processes.
- Focusing an unlisted application pauses game video and game audio while retaining the current buffer. Returning to the same game resumes it.
- The microphone remains independent and continues during game pauses. With microphone recording enabled, the pause retains elapsed time and holds the last game image so microphone speech stays synchronized, without encoding duplicate frames. With the microphone disabled, paused time is removed from the replay timeline.
- Closing the captured window discards its replay and returns to waiting, including when capture was paused. Stopping replay disarms detection; the next game cannot restart it automatically.

The offline catalog in `assets/games/games.json` contains 8,460 game/client names and 8,967 Windows executable rules, derived from the [public Discord detectable-applications catalog](https://discord.com/api/v9/applications/detectable) with local Minecraft client rules. This is a recognition catalog, not a popularity ranking. Generic executable names require a matching game title; custom keywords distinguish shared executables such as `javaw.exe`. Launchers, Windows shell/input windows, cloaked/tool windows and Instant Replay itself are excluded. The catalog is loaded once into an immutable executable index. Only the foreground window is checked, custom rules are indexed too, and process names use a bounded cache; polling does not scan the full catalog or enumerate every process. Detection uses ordinary Win32 window/process queries in `InstantReplay.Core/GameDetector.cs`; it does not scan game memory.

No code is injected into games. ScreenRecorderLib captures windows through Windows Graphics Capture or DXGI Desktop Duplication from the app process.

Minecraft Java runs inside `java.exe` or `javaw.exe`; its launcher executable is not the capture target. Built-in title rules cover vanilla Minecraft, Fast Client, Silent Client, Lunar Client, Badlion Client, Feather Client, TLauncher and Legacy Launcher, including compact client names where applicable. Built-in Minecraft Java rules also require an `LWJGL`, `GLFW30` or `SDL_app` game-window class so Java launcher/control windows are not selected. Games launched through TLauncher or Legacy Launcher that retain the ordinary Minecraft title use the vanilla rule. The recognized game must still be foreground to start or resume capture, and app audio follows the game process rather than its launcher. Explicit custom rules remain available for other Java applications.

Capture follows the game window in real time. Windowed and borderless-fullscreen games are recorded with Windows Graphics Capture on the game window; exclusive fullscreen is recorded with DXGI desktop duplication of the display the game is running on (the display is detected, so multi-monitor setups work). Switching between those modes restarts the replay buffer because the capture source changes.

Game Capture ignores the stored recording method and switches between WGC and DXGI automatically; the chosen method applies to Whole Desktop. Auto uses ScreenRecorderLib's hardware encoder when available. Process audio requires Windows build 20348 or later (Windows 11 supported); a process-audio failure is reported rather than falling back to system audio.

Whole Desktop does not switch capture targets or add special recovery for individual games. Capture startup reports when frames stop arriving so the status indicator can show an error.

**Fullscreen capture limitation:** Windowed and borderless games are captured with Windows Graphics Capture; exclusive fullscreen is captured with DXGI Desktop Duplication. WGC may be unable to capture exclusive fullscreen content when the game owns the display. Video may appear black or frozen while audio continues. Try **Whole Desktop** or use borderless/windowed mode. Protected content may remain unavailable.

ScreenRecorderLib supplies video and audio frames to the managed ring as they are captured. The FPS setting is the target rate; static scenes can produce fewer encoded frames.

Replay saves show a compact WPF-UI card at the top left with the app icon. Successful saves show **Clipped Last N Seconds**, using the saved duration; failed saves show **Failed To Clip** and **See debug log for more details**, with the reason recorded in the log. Save progress is reported while the background copy runs. The card slides in from the left, remains visible for four seconds, then slides out without activating or stealing game focus. The popup requests capture exclusion and is raised above borderless/fullscreen windows on a best-effort basis; legacy exclusive fullscreen can prevent it from appearing, and a popup failure never invalidates the saved clip. Other warnings retain their existing notification path.

Click a gallery replay to play inside the app. The fullscreen button or F switches views; Escape returns from fullscreen. Switching preserves playback position, play/pause state, volume and mute. The inline player follows the recorded aspect ratio with rounded video corners; fullscreen includes an exit control in the corner. Volume waves fade in sequence as volume decreases: outer wave first, then inner wave, then the muted indicator.

## Updates

The **Updates** page sits at the bottom of navigation. **Check for updates** reads the latest stable release from `ghostneverdies/InstantReplay` on GitHub. Numeric version comparison treats `v1.5` and `1.5.0` as equal and offers only newer versions, never a downgrade. Automatic checks run when due at startup and every 24 hours while the app runs; the last attempt is persisted across restarts. Failed checks do not interrupt recording, and manual checks can retry immediately.

When a newer release is found, a dialog over the app offers **Update now** or **Not now**. The reminder appears at most once per 24 hours, including across restarts and repeated manual checks. Reminders wait until the app is in foreground use rather than bringing it above a game or opening it from the tray. Declining keeps recording and leaves the update available on the Updates page.

**Download and install** asks before restarting, downloads the complete `InstantReplaySetup.exe`, and verifies its byte count and GitHub-provided SHA-256 digest. Recording continues during download. After verification, a temporary local PowerShell helper waits for the app to fully exit, runs the installer with `/S -quiet /UPDATE=1 /D=<current app directory>`, waits for installation to finish, and reopens the app as the original user. Windows administrator approval can still appear. Save any replay you want before installing: the replay buffer is discarded on exit. Cancellation or download failure leaves the running app untouched; cancelling elevation reopens the existing app and reports the failure on the Updates page.

Releases are built by manually running the **Release** workflow with a numeric version such as `1.6.0`; it creates the `v1.6.0` tag and release and stamps that version into both assets. Upload `InstantReplaySetup.exe` as a release asset with a SHA-256 digest available through GitHub's API. No token, VPS, patching plugin, or GitHub credentials are embedded in the app. The installer source supports `-quiet` as well as NSIS's `/S`; update mode skips the finish page and browser launch and preserves existing startup and shortcut preferences. It overwrites app files directly instead of launching the uninstaller. Settings and saved recordings are retained.

When preparing a release, keep the committed fallback versions in `InstantReplay.csproj` and `installer/installer.nsi` close to the version you dispatch. The workflow stamps the input version into both, but local builds use the committed values. The updater reads the app's assembly version; uploading an older app under a newer tag would cause it to keep offering that update. There is no automatic installer rollback. A failed installation can be repaired by rerunning the full installer.

## Files the app writes

| Path | Contents |
|---|---|
| `%APPDATA%\InstantReplay\settings.json` | Settings |
| `%APPDATA%\InstantReplay\updates.json` | Last update check, last reminder time and cached release metadata |
| `%APPDATA%\InstantReplay\update-result.json` | Installer result, consumed after reopening |
| `%TEMP%\InstantReplay-Updates\<unique folder>` | Verified installer and temporary local update helper |
| `Pictures\Instant Replay` (default) or your chosen folder | Saved replay folders and MP4 video files |
| `%TEMP%\thumbnails` | Cached replay preview images |
| `%TEMP%\debug_<timestamp>.txt` | Log file |
| `HKCU\Software\Microsoft\Windows\CurrentVersion\Run` | Start with Windows entry |

## License

Instant Replay is licensed under the [MIT License](LICENSE). Bundled third-party components retain their respective upstream licenses and notices, and the installer displays [installer/terms.txt](installer/terms.txt).

## Donations

USDT (TRC-20): `TBLWg9dJtimMijGJtSKGX61DtmZbYaDbkD`
