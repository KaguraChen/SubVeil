# SubVeil Desktop Client

<p align="center">
  <a href="README.md">简体中文</a> | <b>English</b>
</p>

---

Windows desktop client for real-time Chinese subtitle detection and progressive masking (single-file `SubVeil.exe` + `best.onnx`).

<p align="center">
  <img src="../docs/assets/ui-preview.png" alt="SubVeil Desktop UI" width="340" />
</p>

## Features

* **Two-file portable deployment**: Place `SubVeil.exe` and `best.onnx` in the same folder and launch directly (auto-loads `best.onnx`).
* **DirectML GPU acceleration**: Runs YOLO11n inference via ONNX Runtime DirectML on NVIDIA / AMD / Intel GPUs (~6–7 ms and ~167 MB VRAM on RTX 3060), auto-selecting the discrete GPU on hybrid laptops and falling back to CPU automatically if unavailable.
* **Custom detection FPS**: Enter any detection rate from `1` to `60` FPS manually (or pick quick presets `5` / `15` / `30` FPS).
* **Flicker-free WGC + Win32 overlay**: Uses Windows Graphics Capture (WGC) with D3D11 GPU bottom-ROI cropping and `WDA_EXCLUDEFROMCAPTURE` native Win32/GDI tiles so the detector always observes clean subtitles without self-occlusion flicker.
* **Three mask styles**:
  * **Live Blur**: Multi-scale 3-pass separable frosted glass blur adapting to the scene behind the subtitle.
  * **Solid Dark**: Clean rounded veil with customizable color swatches, opacity, and corner radius.
  * **Debug Box**: Crisp translucent outline for inspecting detection boundaries.
* **Causal streaming tracker**: Prevents 1-frame jump glitches, holds across brief dropouts (pixel-diff guarded on scene cuts), smoothly expands along progressive typewriter subtitles, and strictly clips masks against `other_sub` so Japanese/English subtitles remain uncovered.
* **Fast hotkeys & System tray**:
  * `Ctrl + Shift + H`: Global start/stop toggle.
  * Hold `Alt` (configurable: Right Alt / `` ` `` / `F8` / Middle Mouse): Temporarily peek under masks.
* **Offline Video Masking Studio (Live Preview + Bitrate-Preserving Export)**:
  * Click **Video Processing** from the main panel to open the studio window (supports drag-and-drop MP4 / MKV / MOV / AVI / WebM).
  * Scrub any timestamp for **instant live frame preview** (Masked / Split Compare / Original) — adjusting blur strength, opacity, color, corner radius, or bottom ROI refreshes in milliseconds.
  * Render and play short **test clips** (`5s / 10s / 15s / 30s` from any start time) to verify dynamic tracking before full export.
  * Full export matches the source codec (H.264 / HEVC) and bitrate, accelerates with **NVENC** when available, and stream-copies audio losslessly (`-c:a copy`) to keep output size and quality consistent with the original. If FFmpeg is not installed, live screen masking continues to work normally, and Video Processing offers a **one-click built-in FFmpeg installer** into the local app folder.

## Build from Source

Requires **.NET 7.0 SDK** on Windows x64:

```powershell
cd desktop
.\build_release.ps1
```

Outputs `desktop/dist/SubVeil.exe` (bundles ONNX Runtime + DirectML + WGC; requires .NET 7 Desktop Runtime on Windows).
