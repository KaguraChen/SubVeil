# SubVeil Android Client

<p align="center">
  <a href="README.md">简体中文</a> | <b>English</b>
</p>

---

Android real-time Chinese subtitle detection and progressive masking app for foreign-language listening practice (bundles `best.onnx`, supports Android 8.0 – Android 15+, auto-adapts to portrait & fullscreen landscape).

## Features

* **Ready out of the box**: Bundles the trained `YOLO11n` detector (`best.onnx`), and supports importing custom `.onnx` models from device storage.
* **Hardware-accelerated inference**: Runs ONNX Runtime Android with **XNNPACK (ARM NEON SIMD)** acceleration, dry-run verification, and clean CPU fallback.
* **Smart dual-mode capture & tight opaque tiles**:
  * **Android 14+ Single-App Capture (Recommended, Zero-Flicker)**: Choosing "A single app" in the system capture prompt automatically excludes `TYPE_APPLICATION_OVERLAY` masks at the compositor level for flicker-free continuous masking.
  * **Android 8–13 / Entire-Screen Fallback**: Deterministically detects overlay inclusion via a 1-frame corner probe and switches to scene-change-aware clean-frame probing.
  * **Tight-fitted per-subtitle floating tiles**: Renders each active Chinese subtitle line in its own tightly sized non-touch-through tile window, avoiding Android 12+ / OEM anti-tapjacking forced translucency for **true 100% solid opacity** while keeping 95%+ of the screen completely unobstructed for video player touches.
* **Desktop feature parity**:
  * **Live Frosted Blur / Solid Dark / Debug Box** with customizable opacity, blur radius, corner radius, and low-saturation color swatches;
  * Custom **1–60 FPS** input + quick presets (`5` / `10` / `15` / `30`);
  * Bilingual **foreign subtitle protection** and **progressive typewriter lookahead**;
  * Automatic portrait/landscape rotation handling with display cutout alignment.
* **One-hand mobile controls**:
  * **Direct press-to-peek on the mask bar**: Hold directly on a subtitle mask to peek underneath, release to restore;
  * **Draggable floating edge pill**: **Hold** to peek under masks, **Tap** to pause/resume, **Double-tap** to return to settings;
  * **Quick Settings Tile & notification actions** for instant toggle without leaving your player.

> **Note**: Due to Android OS DRM protection (`FLAG_SECURE`), encrypted streaming apps that block screen capture return black frames. Local players (MX Player, mpv, VLC), standard Bilibili/YouTube videos, browsers, and visual-novel games work normally.

## Build from Source

Requires JDK 17+ and Android SDK Platform 35:

1. Place `best.onnx` at `weights/best.onnx` (or `android/app/src/main/assets/best.onnx`).
2. Run inside `android/`:

```powershell
# Windows PowerShell
.\build_release.ps1
```

Or directly via Gradle:

```bash
./gradlew assembleRelease
```

The installable APK is written to `android/dist/SubVeil-android-v1.0.0.apk`.
