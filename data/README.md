# Dataset Layout / 数据集目录规范

[English](#english) | [简体中文](#简体中文)

---

## English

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

### Label Specification

* `0`: `zh_sub` — Chinese subtitle line (Simplified or Traditional), tight bounding box per line.
* `1`: `other_sub` — Non-Chinese subtitle line (Japanese / English), used to prevent false positives on bilingual subtitles and Japanese kanji.
* Background text (signs, phone UI, credits, game `AUTO` buttons, speaker name badges) should **not** be labeled and should be kept as hard negative samples.

---

## 简体中文

`data/dataset/` 下的所有图片/标签文件以及压缩包（`*.zip`）均已被 `.gitignore` 忽略，不会提交到 Git。

标准 YOLO 目录结构如下：

```text
data/dataset/
├── dataset.yaml
├── classes.txt
├── images/
│   ├── train/    # 画面底部 35% 裁剪帧（.jpg）
│   └── val/      # 独立番剧/视频源验证集（与训练集无视频源重叠）
└── labels/
    ├── train/    # YOLO 归一化标注文件（.txt）；无字幕负样本为空文件
    └── val/
```

### 标注规范

* `0`: `zh_sub` —— 中文字幕行（简体或繁体），按行紧贴外缘标注。
* `1`: `other_sub` —— 非中文字幕行（日文 / 英文），用于在双语字幕和日文汉字场景下防止误遮。
* 背景干扰文字（店铺招牌、手机界面、片尾滚动演职员表、游戏 `AUTO` 按钮、角色名牌等）**不予标注**，保留为空标签作为困难负样本。
