# SubVeil

<p align="center">
  <b>Real-time Chinese subtitle detection &amp; progressive masking for foreign-language listening practice.</b><br/>
  <a href="README.md">English</a> | <a href="README_zh.md">简体中文</a>
</p>

---

## Overview

**SubVeil** automatically detects and masks Chinese subtitles on screen in real time while watching anime, movies, or visual novels — helping you train foreign-language listening without being distracted by native-language translations.

Instead of static manual blur boxes or slow full-frame OCR, SubVeil trains an ultra-lightweight single-stage detector (**YOLO11n**) on the bottom 35% subtitle region to distinguish Chinese subtitles (`zh_sub`) from foreign subtitles (`other_sub`, e.g., Japanese / English) in just a few milliseconds. This enables responsive masking for both full-line and progressively revealed (typewriter) subtitles.

## Features

* **Universal screen-level masking**: Works across local players (PotPlayer, mpv), browsers (Bilibili, YouTube), and game/visual novel videos.
* **Bilingual-aware (`zh_sub` vs `other_sub`)**: Masks Chinese translations while leaving Japanese/English subtitles untouched.
* **Progressive subtitle friendly**: Trained with both anime full-line subtitles and progressively revealed game/visual-novel subtitles, plus synthetic short (1–4 character) prefixes.
* **Ultra-low latency**: Single-stage rectangular YOLO11n exported to static ONNX (`[1, 3, 256, 960]`) for multi-dozen FPS local inference.

## Project Structure

```text
SubVeil/
├── README.md            # English documentation
├── README_zh.md         # Simplified Chinese documentation
├── data/                # Local dataset storage (ignored by Git; see data/README.md)
├── training/            # Server-side training, evaluation, and ONNX export pipeline
│   ├── configs/         # YAML training configurations
│   ├── train.py         # CLI training entry point
│   ├── evaluate.py      # Per-class validation evaluation
│   ├── export.py        # ONNX export & latency benchmark
│   └── requirements.txt
└── desktop/             # Real-time desktop screen-capture & masking UI (Phase 2)
```

## Detection Specification

| Class ID | Name | Purpose |
| :---: | :--- | :--- |
| `0` | `zh_sub` | Simplified / Traditional Chinese subtitles (masked in real time) |
| `1` | `other_sub` | Japanese / English subtitles (distinguished to avoid masking foreign lines) |

* **Input ROI**: Bottom 35% of the video/screen, horizontally normalized (`1280×252` for 16:9, `1280×280` for 16:10, `1280×336` for 4:3) and trained with `imgsz=960, rect=True`.
* **Export Target**: Static ONNX (`[1, 3, 256, 960]`) for ONNX Runtime (DirectML / CUDA / CPU).

## Quick Start

1. **Prepare dataset**: Follow [data/README.md](data/README.md).
2. **Train & export model**: Follow [training/README.md](training/README.md).
3. **Run desktop masking client**: See [desktop/README.md](desktop/README.md) *(in development)*.
