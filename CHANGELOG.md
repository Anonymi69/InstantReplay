# Changelog

All notable changes to Instant Replay are documented in this file.
Newest entries go on top.

## Unreleased

### New

- **Managed capture engine.** The native C++ engine, `IR_*` ABI and injected capture/overlay DLLs are gone. Recording, AAC audio, MP4 output and replay saving now use ScreenRecorderLib 7.0.1 from managed .NET code.
- **Fragmented-MP4 replay ring.** ScreenRecorderLib writes fragmented MP4 to a temporary file. The app keeps the initialization segment plus the recent fragments within a byte budget derived from the selected bitrate. Saves copy a keyframe-aligned suffix without re-encoding; if no keyframe exists after the requested point, the clip starts at the earliest available keyframe.
- **Managed encoder detection.** Capability reporting maps H.264 and HEVC hardware/software support for ScreenRecorderLib. AV1 preferences fall back to H.264 because ScreenRecorderLib does not expose an AV1 encoder.
- **Reworked home page.** A single hero card now carries the status pill, the hotkey pill, the monitor/refresh artwork and the **Save Replay** / **Start Replay** actions. Live CPU and memory cards underneath adopt the system accent colour and keep a short sparkline history; the sparklines switch to the alert colour at 90% or above.
- **Native WPF replay player.** Replays now open in a separate WPF `MediaElement` window owned by the main window. WebView2 is no longer required for playback.

### Fixed

- **Low frame rate and distorted audio.** Replay capture now uses ScreenRecorderLib's H.264/HEVC and AAC pipeline with the configured frame rate and audio inputs instead of the failing native pipeline.
- **Hotkey save froze the UI.** Saving runs on a background task and reports progress while the copy completes. The encoding notification no longer waits ten seconds before appearing or leaves the app stuck.
- **Hotkey during silent recovery froze the app.** Recorder stop/dispose no longer holds the engine operation lock, status polls avoid the lock-order inversion, and a save requested during recovery waits on a worker instead of blocking the UI thread.
- **Capture health turned red after a few minutes.** Ring compaction copied the whole replay file on the recorder callback thread, starving capture of frames. Compaction now runs on a background task and copies only a short tail under the stream lock when swapping files.
- **Health bar reported a false stall on a quiet desktop.** ScreenRecorderLib only raises frame events when it produces frames, so a still image could leave the frame heartbeat unchanged. Health is now based on the recorder's own status; if frames genuinely stop arriving, the recorder restarts silently instead of showing an error.
- **Unreadable clips after ring compaction.** The ring flushes buffered writes before a second handle reads it, derives sample offsets from the fragment's current position, and patches only the saved fragment metadata.
- **Restart and settings changes froze the app.** Exit no longer blocks the dispatcher waiting for engine cleanup, and the tray restart helper waits for the old process to release the single-instance mutex before launching the new one. Switching capture method now applies without leaving the UI stuck.
- **Settings page could crash while scrolling.** Every visit to Settings re-applied a staggered entrance animation that put a `CompositeTransform` on each card. That animating layer clashed with mouse-wheel scrolling inside the page's `ScrollViewer` and could take the process down with a stowed exception in `Microsoft.UI.Xaml.dll`. Settings now uses only the page-level fade.

### Changed

- **One replay at a time.** Opening another replay closes the current player window before the new one opens. If the replay being played is deleted from the gallery, the player closes and releases the file before deletion.
- **Permanent deletion.** Gallery deletion removes the replay folder immediately instead of sending it to the Recycle Bin.
- **WebView2 removed.** Playback uses WPF `MediaElement`, so the WebView2 package, runtime check and bundled player page are gone.
- **MP4 output only.** Saved clips always use the `.mp4` extension; the Advanced container picker is fixed to MP4.
- **No game injection.** Clip notifications use the WPF-UI popup. ScreenRecorderLib captures windows through Windows Graphics Capture or DXGI Desktop Duplication from the app process.
- **MIT license.** The project is now licensed under the MIT License. The installer notice and documentation were updated to match.
- **Installer and release payload.** The publish payload now lives in `<install dir>\ship`, with `ScreenRecorderLib.dll` next to the managed assemblies. Native engine and hook directories are no longer built, shipped or cleaned up. The release workflow verifies the managed playback payload instead of native binaries. Updating an older flat install still migrates it into `ship` once.
- **Source layout.** Native engine, hook and overlay sources were removed. Audio endpoint COM interop moved to `InstantReplay.Services/AudioEndpointInterop.cs`, and the fragmented-MP4 ring lives in `InstantReplay.Core/FragmentedMp4ReplayStream.cs`.
- Temporary first-chance and `AppDomain` crash-diagnostic hooks were removed from `App.xaml.cs`.
- **Releases are manual.** `.github/workflows/release.yml` now runs only from `workflow_dispatch`; tag pushes and published releases no longer start it. A run takes the version as input, stamps it into the app and installer, creates tag `v<version>` at the dispatched commit and publishes the GitHub Release, so the in-app updater keeps reading the latest stable release.

### Notes

- Existing saved replays remain compatible. AV1 settings are accepted for compatibility but produce H.264 output.
- The replay ring is a temporary fragmented-MP4 file and is discarded on exit.
- Debug logs report capture progress and save failures; they no longer report native buffer memory usage.

## 1.6 - 2026-11-04

### New

- **In-game graphics capture.** Supported Direct3D 9, Direct3D 11, Direct3D 12 and OpenGL games (including Minecraft Java) are captured inside the game process: `capture_hook.dll` reads the back buffer after the game renders and before it presents. Exclusive fullscreen and windowed play both work without a Windows Graphics Capture session, and switching windowed/fullscreen no longer restarts the buffer. Vulkan and any game where the hook cannot start use WGC until a synchronized direct path is complete.
- **Anti-cheat-aware injection.** Games protected by kernel-level or injection-detecting anti-cheat are never injected. The data-driven list lives in `assets/games/anticheat_games.json` (Vanguard, Easy Anti-Cheat, BattlEye, Ricochet, GameGuard, XignCode, Warden and similar); those titles stay on WGC. If the list cannot be loaded, injection is disabled and a warning is logged.
- **In-game clip card.** `overlay_hook.dll` draws the same card as the WinUI popup (colors, icon, live encode percentage, morph to success/error, entrance and exit slides) directly into the game's back buffer after the frame has been read, so the card is never recorded. It installs no keyboard or mouse hooks and does not change game focus. Without the hook, the existing WinUI popup is used.
- **Hook diagnostics.** When debug logging is enabled, both hooks append `[DEBUG]` lines to the app's debug log (load, hook enablement, frame-ring creation, capture size, card show/hide and errors).
- **Advanced settings:** *Video encoder* (Auto plus hardware and software Media Foundation MFTs), *Rate control* (CBR or VBR) and *Encoder preset* (Speed, Balanced, Quality). Encoder, rate control and preset apply when recording restarts.
- **AAC audio.** Saved replays contain AAC audio instead of uncompressed PCM, which makes files considerably smaller.
- **Clear errors.** If no encodable Media Foundation MFT can be opened, recording does not start and the app says why. There is no silent fallback.
- **Tag-driven releases.** `.github/workflows/release.yml` builds the portable ZIP and the installer on every version tag, stamps the tag version into the app and installer, and attaches both files to the GitHub Release.

### Fixed

- **Output bitrate was lower than the selected quality preset.** Encoders now use constant bitrate (CBR) by default instead of variable bitrate, which was undershooting. Very static scenes can still come in under target.
- **Exclusive-fullscreen hooked games.** The in-game hook removes the WGC black/frozen-frame problem for supported Direct3D 9, Direct3D 11, Direct3D 12 and OpenGL titles; WGC remains the fallback for unsupported or protected games.
- **Hook debug lines no longer overwrite app log lines.** Both processes append with `FILE_APPEND_DATA`, so `[DEBUG]` lines from the injected hooks interleave correctly with the app's own log.
- **Clip notification lifetime** is four seconds for success and failure, matching the WinUI card.

### Notes

- Clips may begin up to one second (one keyframe interval) before the requested start, with audio covering the same span, so audio and video always stay in sync.
- Preset bitrates are unchanged, but because CBR now holds them as a target, clips can be somewhat larger than in 1.5 on simple scenes.

## 1.5 - 2026-11-01

### New

- **NVIDIA NVENC hardware encoding.** On NVIDIA GPUs, Instant Replay encodes H.264 directly through the NVENC SDK. Frames go from capture to the encoder entirely on the GPU, with no CPU copies. Requires NVIDIA driver 522.25 or newer.
- **Automatic fallback.** If NVENC isn't available (non-NVIDIA GPU, old driver, or an error), the app falls back to Media Foundation as before.
- **Better diagnostics.** The log shows which encoder is active, and the failure code if NVENC couldn't start.
- **Advanced options (environment variables):**
  - `IR_NVENC=0` turns NVENC off.
  - `IR_NVENC_PRESET=1..7` picks the speed/quality preset (default `5`).

### Fixed

- **Window opened at the wrong size when restored from the tray.** Double-clicking the tray icon now restores the window at its normal size.
- **"We couldn't create the data directory" WebView2 error.** WebView2 no longer writes to `Program Files`. It now uses `%TEMP%\InstantReplay\WebView2` and recreates it if it gets cleaned up.
- **Title bar close button misplaced.** The close button now sits flush with the window edge and follows the rounded corner.

### Performance

- **Zero-copy DXGI capture.** Previously every frame was copied from the GPU to the CPU and back, causing frame drops at high resolutions. Frames now stay on the GPU, and only the small area around the mouse cursor touches the CPU. This applies when capture and encoding run on the same GPU; otherwise the previous path is used. Set `IR_DXGI_READBACK=1` to force the previous path.
- **Constant frame rate output (DXGI and WGC).** If no new frame arrives within a frame interval, the previous frame is repeated. Clips now report the target frame rate (for example 60 fps) instead of a lower average. Repeats stop while recording is paused.

### Notes

- Preset bitrates are unchanged (High at 60 fps is 9000 kbps at any resolution).
- Static scenes use slightly more CPU/GPU than before, because a repeated frame is encoded for every interval with no new frame.
- AMD AMF support is not included yet.
