# Security

Instant Replay is a free, open-source replay recorder. This document describes the app's capture behavior, update access, local data and installer permissions.

## What the app does

- Captures the screen and audio continuously while recording is running, and keeps the most recent 30, 60 or 120 seconds in a bounded temporary fragmented-MP4 file.
- Writes an MP4 video file to disk only when you save a replay (hotkey, button or tray menu). Existing output files are not overwritten or deleted by a failed save.
- Whole Desktop captures the selected monitor and system audio, without game detection or focus rules.
- Game Capture captures eligible foreground games from an offline catalog and user-added executable/title rules. Changing to another eligible window clears the old buffer and changes process-audio capture to that window's process tree. Unlisted foreground apps pause game video/audio; returning to the same game resumes the retained buffer. Closing the captured window clears its buffer and returns to waiting.
- Shell/input, Explorer, cloaked/tool/untitled windows and the recorder are excluded. These are selection rules, not a security boundary. Custom executable rules match filenames, not signed identities or full executable paths.
- An enabled microphone keeps recording during game pauses. Saved footage holds the last game image during that interval to preserve audio synchronization. Stop replay or disable microphone recording when microphone capture is unwanted.
- Game Capture uses Windows process-loopback audio (build 20348+). It never silently substitutes system audio when process capture fails. Process trees can include audio from child processes. Whole Desktop audio can include every application.
- Game Capture recreates its session and discards the buffered replay after a settled window-mode, size or display change. It rechecks foreground eligibility before restarting and does not switch to desktop capture when a game session fails.
- Detection checks only the foreground window, using an immutable executable index and bounded process-name cache. It reads window metadata, executable paths and window properties using Win32 APIs. It does not read game memory, run selected executables or require elevated privileges.
- No code is injected into games. ScreenRecorderLib captures windows through Windows Graphics Capture or DXGI Desktop Duplication from the app process, and clip notifications use the external WPF-UI popup.
- Built-in Minecraft Java/client rules match `java.exe` or `javaw.exe`, a recognized game/client title, and a native `LWJGL`, `GLFW30` or `SDL_app` game-window class. A launcher title or Java executable alone does not authorize capture. Audio is scoped to the actual game process tree. Window classes and titles are selection hints, not signed application identities; explicit custom rules retain their user-defined scope.
- Registers one global hotkey (default `Ctrl + Numpad *`). It does not install a keyboard hook and does not read keystrokes.
- Runs as a normal user process (`asInvoker`), with a tray icon. Save successes and failures show a transient popup above other windows without activating it. It requests exclusion from screen captures, although Windows capture exclusion is not a security guarantee. The external popup does not inject into games; exclusive fullscreen visibility is best effort.
- A named mutex allows one running instance. Additional launches signal the existing window and exit before creating a capture engine. An abandoned mutex can be acquired after a crash; the app does not periodically terminate other processes by name.
- Optionally starts with Windows through a per-user `Run` registry entry (`--tray`).
- Shows a warning if capture stops producing frames, and writes a log file to `%TEMP%`.

## What the app does not do

- No runtime network access for recording or game detection. The bundled recognition catalog is read locally; it is not fetched or updated from Discord at runtime. Recordings are not uploaded.
- No telemetry, analytics or tracking.
- No background services or scheduled tasks.
- No modification of system files or Windows settings beyond its own registry entries.
- The app targets .NET Framework 4.8 and requires WebView2 for local replay playback. It uses no Java helpers or virtual audio drivers; recording and MP4 writing use ScreenRecorderLib.

The GitHub button opens the project's page in your browser; an interactive installer can also open it after installation. When the WebView2 Runtime is missing, a persistent warning has a **Download WebView2** button that opens Microsoft's official Runtime download page. The app does not automatically download or install WebView2.

## Updates and network access

The app contacts GitHub's public Releases API for `ghostneverdies/InstantReplay` when you request an update check and automatically at most once per 24 hours while running. Manual checks may run more often. It sends the app version in its User-Agent and uses no embedded access token. GitHub receives the connection's public IP address. Release metadata and check times are cached locally; failures do not stop recording. Update checks do not upload settings, game information, audio, or recordings.

Installing requires an explicit **Download and install** or **Update now** action. The app accepts only newer numeric stable versions and the expected `InstantReplaySetup.exe` asset from this repository's HTTPS release URLs. Download redirects must remain on supported GitHub asset hosts. It checks download size and SHA-256 before handing off, and the helper rechecks the hash before execution. These checks detect corrupted or mismatched downloads; they rely on GitHub and the repository owner's account and are not an independent publisher signature. The updater refuses automatic installation when the release lacks a valid checksum.

An in-app reminder can also offer **Update now** and **Not now**, at most once every 24 hours. Its timestamp is persisted independently of update checks. It waits until the app is in foreground use. Declining performs no download, installation, or capture restart; choosing **Update now** authorizes the same verified installer flow.

A locally generated, temporary PowerShell helper runs without a visible console, waits for the app to exit, requests elevation for the NSIS installer, and reopens the app under the original user after the installer exits. **Restart App** uses a similar hidden local helper that waits for the old process to release the single-instance mutex before launching a new one. These helpers use `-NoProfile -NonInteractive -ExecutionPolicy Bypass` for their own locally written scripts; they do not change the machine's execution-policy settings or download scripts. Administrator approval remains controlled by Windows. Installation and restart clear the current replay buffer. Download cancellation leaves capture running. No updater service or scheduled task is installed.

## Capture implementation

ScreenRecorderLib uses Windows Graphics Capture or DXGI Desktop Duplication for video and WASAPI for audio, depending on the selected source. H.264 or HEVC frames and AAC audio are written as fragmented MP4 into a temporary file. The app keeps an initialization segment plus the recent fragments and discards older fragments as the ring fills. No shader source is compiled at runtime, no code is injected into other processes, and capture does not require elevation, bypass protected content, or guarantee a particular frame rate.

Gallery previews are generated locally through Windows thumbnail services or direct extraction of a video frame. Unreadable cached previews are regenerated. Thumbnail generation does not upload video or preview images.

Saving copies a keyframe-aligned suffix of the fragmented MP4 to the chosen destination on a background task. Metadata is patched so the resulting file starts cleanly; if no suitable keyframe exists after the requested point, the save falls back to the earliest keyframe rather than writing an undecodable clip. The reader flushes the ring before copying so buffered writes are visible. Failure details stay in the local log.

The app arms replay on startup and can continue while minimized to the tray. Game Capture waits for an eligible foreground target; Whole Desktop begins recording the selected monitor. Stop replay buffering from the app when capture is no longer wanted. Window filtering does not remove sensitive content inside an eligible application, and microphone input may contain ambient audio. Protected content and some fullscreen games may not be available through Windows capture APIs.

## Data on disk

| Location | Contents |
|---|---|
| `%APPDATA%\InstantReplay\settings.json` | Settings |
| `%APPDATA%\InstantReplay\updates.json` | Check time, reminder time and cached release metadata |
| `%APPDATA%\InstantReplay\update-result.json` | Result consumed after restarting |
| `%TEMP%\InstantReplay-Updates\<unique folder>` | Downloaded installer and local helper, removed after completion when possible |
| `Pictures\Instant Replay` (default) or your chosen folder | Saved replay folders and video files |
| `%TEMP%\thumbnails` | Cached video-frame previews |
| `%TEMP%\debug_<timestamp>.txt` | Log file |

Preview images can contain the same sensitive content as their source recordings. Local logs can include replay paths, capture target names, microphone device names and failure details. Review logs before sharing them publicly.

## Installer

`InstantReplaySetup.exe` is built with NSIS from `installer/installer.nsi` and requires administrator rights. It:

1. Copies the app payload to `Program Files\Instant Replay\ship` and writes the `InstantReplay.lnk` launcher beside it
2. Registers an Instant Replay uninstall entry and an `.ir` file type entry under `HKLM`
3. Adds a start-with-Windows entry under `HKCU`
4. Creates Start Menu and optional desktop shortcuts that launch `ship\InstantReplay.exe`
5. Opens the project's GitHub page after an interactive install

Existing-install detection and the destructive rollback script have been removed. Installation writes directly into the selected directory. Silent update mode (`/S -quiet /UPDATE=1`) shows no installer wizard or finish page, preserves startup and shortcut preferences, and leaves restart to the non-elevated update helper. It does not uninstall the previous version or delete settings and recordings. An older flat install is migrated into `ship\` once; only files written by the old installers are removed from the root. If installation fails partway through, there is no automatic rollback; rerunning the full installer can repair the app files.

The uninstaller stops the app, removes the registry entries and shortcuts, then deletes its own `ship` folder, the `InstantReplay.lnk` launcher and the install folder if nothing else is left in it. It can optionally delete recordings in the default `Pictures\Instant Replay` folder, and it leaves `%APPDATA%\InstantReplay` in place.

## Why antivirus software may flag it

Screen capture, a temporary replay file, a global hotkey, and a startup entry are patterns also seen in malware. Everything the app does is in this repository.

## Reporting

Open an issue on the GitHub repository.
