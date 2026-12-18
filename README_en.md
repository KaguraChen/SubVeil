# SubVeil

<p align="center">
  <b>Real-time Chinese subtitle detection &amp; progressive masking for foreign-language listening practice (Windows + Android).</b><br/>
  <a href="README.md">简体中文</a> | <b>English</b>
</p>

---

## Preview

### 1. Bilingual Anime Real-Time Masking (Chinese Masked · Japanese Preserved)

![Bilingual anime frosted blur masking comparison](docs/assets/demo-bilingual-anime.jpg)

### 2. Progressive Typewriter Subtitle Tracking (Visual Novels / Story Videos)

![Progressive subtitle masking sequence](docs/assets/demo-progressive-pjsk.jpg)

### 3. Windows Desktop Control Panel

<p align="center">
  <img src="docs/assets/ui-preview.png" alt="SubVeil Windows Desktop UI" width="360" />
</p>

---

## Overview

**SubVeil** automatically detects and masks Chinese subtitles on screen in real time while watching anime, movies, or visual novels — helping you train foreign-language listening without being distracted by native-language translations.

Instead of static manual blur boxes or slow full-frame OCR, SubVeil trains an ultra-lightweight single-stage detector (**YOLO11n**) on the bottom 35% subtitle region to distinguish Chinese subtitles (`zh_sub`) from foreign subtitles (`other_sub`, e.g., Japanese / English) in just a few milliseconds. This enables responsive masking for both full-line and progressively revealed (typewriter) subtitles.

## Features

* **Cross-platform ready out of the box (Windows + Android)**:
  * **Windows (Full · With Offline Video Processing)**: Portable `SubVeil.exe` + `best.onnx` with real-time screen masking **plus** an offline video studio (live frame preview, clip test & bitrate-preserving full export);
  * **Windows (Live-Only)**: Lightweight real-time screen/window masking only — no FFmpeg required;
  * **Android (Live-Only)**: Single ~23 MB APK with `best.onnx` bundled (Android 8.0 – Android 15+, portrait & fullscreen landscape).
* **Offline Video Masking Studio (Windows Full Edition)**:
  * Drag and drop local `MP4 / MKV / MOV / AVI / WebM` videos, scrub any timestamp for instant live preview (Masked / Split Compare / Original);
  * Render and play short **test clips** (`5s / 10s / 15s / 30s`) before committing to full-video processing;
  * Matches source codec (H.264 / HEVC) and bitrate, accelerates with **NVENC**, and stream-copies audio losslessly (`-c:a copy`) to preserve original file size and quality.
* **Universal screen-level masking**: Works across local players (PotPlayer, mpv, MX Player), Bilibili, YouTube, browsers, and visual-novel games without requiring external subtitle files.
* **Flicker-free capture & true solid opacity**:
  * Windows uses WGC + D3D11 GPU cropping and `WDA_EXCLUDEFROMCAPTURE` native Win32/GDI tiles;
  * Android 14+ uses Single-App capture (automatically excluding overlays for zero flicker) paired with tight-fitted per-subtitle opaque floating tiles (avoiding Android 12+ / OEM anti-tapjacking forced translucency), with automatic fallback on Android 8–13.
* **Hardware-accelerated low latency**:
  * Windows: DirectML GPU (~**6–7 ms/frame**, ~**167 MB VRAM** on RTX 3060);
  * Android: ONNX Runtime **XNNPACK (ARM NEON)** with clean CPU fallback.
* **Bilingual-aware (`zh_sub` vs `other_sub`)**: Explicitly distinguishes Chinese from Japanese/English lines and clips mask bounds against `other_sub` so foreign subtitles remain uncovered.
* **Progressive subtitle friendly**: Trained with anime full-line subtitles, progressively revealed visual-novel subtitles, and synthetic short (1–4 character) prefixes, paired with a causal streaming tracker and rightward lookahead smoothing.
* **Flexible styling & controls**: Supports **Live Frosted Blur / Solid Dark / Debug Box**, custom **1–60 FPS** input; Windows offers global `Ctrl + Shift + H` and hold-`Alt` peek, while Android offers **direct press-and-hold peek on the mask bar / edge floating pill** and a **Quick Settings Tile**.

## Model Performance

Trained `YOLO11n` across 93 distinct video sources (70 anime + 23 progressive visual-novel videos, strictly source-disjoint train/val split; exported to static ONNX `[1, 3, 256, 960]`, 10.05 MB):

| Class | Precision | Recall | mAP@50 | mAP@50-95 |
| :--- | :---: | :---: | :---: | :---: |
| `0: zh_sub` (Chinese subtitles) | 96.6% | 97.6% | **98.9%** | 81.6% |
| `1: other_sub` (Foreign subtitles) | 90.0% | 94.9% | **95.6%** | 73.1% |

## Project Structure

```text
SubVeil/
├── README.md              # Simplified Chinese documentation (default)
├── README_en.md           # English documentation
├── docs/assets/           # Demo comparisons & UI preview screenshots
├── data/                  # Local dataset storage (ignored by Git; see data/README_en.md)
├── training/              # Training, evaluation, ONNX export & offline streaming video inference
│   ├── configs/           # YAML training configurations
│   ├── train.py           # CLI training entry point
│   ├── evaluate.py        # Per-class validation evaluation
│   ├── export.py          # ONNX export & latency benchmark
│   ├── detector.py        # ONNX Runtime detector wrapper
│   ├── stream_tracker.py  # Causal streaming tracker & foreign-subtitle clipping
│   ├── video_infer.py     # Offline streaming video validation script
│   └── requirements.txt
├── desktop/               # Windows desktop real-time capture & masking client (.NET 7 / WPF + Win32)
│   ├── Core/              # WGC capturer, DirectML detector, stream tracker, settings
│   ├── UI/                # Control panel, flicker-free native overlay, system tray
│   └── build_release.ps1  # Single-file SubVeil.exe release script
└── android/               # Android mobile real-time capture & masking client (Kotlin / Jetpack Compose)
    ├── app/src/main/      # ONNX Runtime (XNNPACK), tracker, tight opaque tiles, floating pill & QS tile
    └── build_release.ps1  # Unit tests + Release APK build script
```

## Quick Start

1. **Download prebuilt release (recommended)**: Grab the edition you need from [Releases](https://github.com/KaguraChen/SubVeil/releases):
   - **Windows Full (With Offline Video Processing)**: `SubVeil-v1.2.0-win-x64-with-video.zip` (`SubVeil.exe` + `best.onnx`; requires [.NET 7 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/7.0), plus `ffmpeg`/`ffprobe` in PATH or beside the exe for offline video export).
   - **Windows Live-Only (No Offline Video Processing)**: `SubVeil-v1.2.0-win-x64-live-only.zip` (`SubVeil.exe` + `best.onnx`; real-time screen masking only, no FFmpeg needed).
   - **Android (Live-Only)**: `SubVeil-v1.2.0-android-live-only.apk` (model bundled); on Android 14+, choose "A single app" in the system share dialog for zero-flicker masking.
   - **Standalone Model Weights**: `SubVeil-v1.2.0-yolo11n-best.onnx` for building from source or custom integration.
2. **Build desktop / Android from source**: See [desktop/README_en.md](desktop/README_en.md) and [android/README_en.md](android/README_en.md).
3. **Prepare dataset & train**: See [data/README_en.md](data/README_en.md) and [training/README_en.md](training/README_en.md).

---

## Acknowledgements

This project — including data preparation, model training, causal streaming tracking, and both the Windows and Android clients — was developed with assistance from **Gemini**.
