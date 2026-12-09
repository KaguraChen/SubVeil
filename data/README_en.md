# Dataset Layout

<p align="center">
  <a href="README.md">简体中文</a> | <b>English</b>
</p>

---

All image/label files under `data/dataset/` and archives (`*.zip`) are ignored by Git.

Expected YOLO directory structure:

```text
data/dataset/
├── dataset.yaml
├── classes.txt
├── images/
│   ├── train/    # Bottom-35% cropped frames (.jpg)
│   └── val/      # Held-out anime/video sources (no source overlap with train)
└── labels/
    ├── train/    # YOLO normalized labels (.txt); empty file for negative samples
    └── val/
```

## Label Specification

* `0`: `zh_sub` — Chinese subtitle line (Simplified or Traditional), tight bounding box per line.
* `1`: `other_sub` — Non-Chinese subtitle line (Japanese / English), used to prevent false positives on bilingual subtitles and Japanese kanji.
* Background text (signs, phone UI, credits, game `AUTO` buttons, speaker name badges) should **not** be labeled and should be kept as hard negative samples.
