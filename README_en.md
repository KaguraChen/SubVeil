# SubVeil

<p align="center">
  <b>Real-time Chinese subtitle detection &amp; progressive masking for foreign-language listening practice.</b><br/>
  <a href="README.md">简体中文</a> | <b>English</b>
</p>

---

## Overview

**SubVeil** automatically detects and masks Chinese subtitles on screen in real time while watching anime, movies, or visual novels — helping you train foreign-language listening without being distracted by native-language translations.

Instead of static manual blur boxes or slow full-frame OCR, SubVeil trains an ultra-lightweight single-stage detector (**YOLO11n**) on the bottom 35% subtitle region to distinguish Chinese subtitles (`zh_sub`) from foreign subtitles (`other_sub`, e.g., Japanese / English) in just a few milliseconds. This enables responsive masking for both full-line and progressively revealed (typewriter) subtitles.

## Features

* **Two-file portable Windows client**: Packages into a single `SubVeil.exe` — just place it beside `best.onnx` and launch.
* **Universal screen-level masking**: Captures any monitor or player window (PotPlayer, mpv, Bilibili, YouTube, visual novels) without requiring external subtitle files.
* **Flicker-free WGC + native Win32 overlay**: Uses Windows Graphics Capture (WGC + D3D11 GPU bottom-ROI cropping) and `WDA_EXCLUDEFROMCAPTURE` native Win32/GDI overlay tiles so the detector always sees clean underlying subtitles without self-occlusion flicker.
* **DirectML GPU acceleration**: Runs ONNX Runtime DirectML on NVIDIA / AMD / Intel GPUs (~**6–7 ms/frame** and ~**167 MB VRAM** on RTX 3060), automatically selecting the discrete GPU on hybrid laptops and falling back to CPU when unavailable.
* **Bilingual-aware (`zh_sub` vs `other_sub`)**: Explicitly distinguishes Chinese from Japanese/English lines and clips mask bounds against `other_sub` so foreign subtitles remain uncovered.
* **Progressive subtitle friendly**: Trained with anime full-line subtitles, progressively revealed visual-novel subtitles, and synthetic short (1–4 character) prefixes, paired with a causal streaming tracker and rightward lookahead smoothing.
* **Flexible styling & controls**: Supports **Live Frosted Blur / Solid Dark / Debug Box**, custom **1–60 FPS** detection rate input, global `Ctrl + Shift + H` toggle, and hold-`Alt` temporary peek.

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
└── desktop/               # Windows desktop real-time capture & masking client (.NET 7 / WPF + Win32)
    ├── Core/              # WGC capturer, DirectML detector, stream tracker, settings
    ├── UI/                # Control panel, flicker-free native overlay, system tray
    └── build_release.ps1  # Single-file SubVeil.exe release script
```

## Quick Start

1. **Run the Windows desktop client**: See [desktop/README_en.md](desktop/README_en.md) — place `SubVeil.exe` and `best.onnx` in the same folder and launch.
2. **Prepare a custom dataset**: See [data/README_en.md](data/README_en.md).
3. **Train & export the model**: See [training/README_en.md](training/README_en.md).
