# SubVeil

<p align="center">
  <b>面向外语听力训练的实时中文字幕自动检测与流式跟随遮挡工具。</b><br/>
  <b>简体中文</b> | <a href="README_en.md">English</a>
</p>

---

## 效果展示

### 1. 双语动漫实时遮挡（仅遮中文 · 保留日文字幕）

![双语动漫实时毛玻璃遮挡效果对比](docs/assets/demo-bilingual-anime.jpg)

### 2. 逐字渐出字幕流式跟随（视觉小说 / 剧情视频）

![逐字渐出字幕流式跟随效果](docs/assets/demo-progressive-pjsk.jpg)

### 3. Windows 桌面端控制面板

<p align="center">
  <img src="docs/assets/ui-preview.png" alt="SubVeil Windows 桌面端界面" width="360" />
</p>

---

## 项目简介

**SubVeil** 用于在看番、看电影或观看视觉小说/剧情视频时，实时自动检测屏幕底部的**中文字幕**并进行动态遮挡，帮助你把注意力从阅读中文翻译转回外语听力训练。

不同于传统的手动固定遮挡条或高延迟整图 OCR，SubVeil 基于轻量级单阶段目标检测模型（**YOLO11n**），仅对画面底部 35% 的字幕区域进行毫秒级推理，精准区分**中文字幕（`zh_sub`）**与**外文字幕（`other_sub`，如日文/英文）**，能够同时应对整句出现和逐字渐出（打字机式）的字幕。

## 核心特性

* **极简双文件桌面端**：Windows 客户端打包为单个 `SubVeil.exe`，与 `best.onnx` 放同目录即可双击运行。
* **全平台画面通用**：直接捕获屏幕或指定播放器窗口（PotPlayer、mpv、B 站、YouTube、游戏剧情等），不依赖外挂字幕文件。
* **无闪烁 WGC 透视捕获**：基于 Windows Graphics Capture（WGC + D3D11 GPU 裁剪）与 `WDA_EXCLUDEFROMCAPTURE` 原生 Win32/GDI 遮罩层，截屏自动穿透遮罩本身，避免自遮挡闪烁。
* **DirectML GPU 硬件加速**：支持 NVIDIA / AMD / Intel 显卡加速（RTX 3060 实测约 **6~7 ms / 帧**，显存占用约 **167 MB**），双显卡笔记本自动优先调用独显，无 GPU 自动回退 CPU。
* **双语精准避让**：显式区分 `zh_sub` 与 `other_sub`，并在流式跟踪阶段对外文字幕区域做边界裁剪，确保只遮中文、不压日/英文字幕。
* **逐字渐出跟随**：训练集涵盖动漫整句字幕、视觉小说/游戏逐字渐出字幕与 1~4 字短字幕合成样本，配合因果流式跟踪与向右生长前瞻平滑，跟随扩展流畅稳定。
* **丰富遮罩与便捷交互**：支持**毛玻璃实时模糊 / 纯色遮罩 / 绿框调试**三种样式、手动输入 **1~60 FPS** 检测帧率、`Ctrl + Shift + H` 全局开关与按住 `Alt` 临时透视偷看。

## 模型指标

在 93 个独立视频源（70 部动漫 + 23 部逐字渐出游戏视频，按视频源严格隔离划分训练/验证集）上训练的 `YOLO11n`（静态 ONNX `[1, 3, 256, 960]`，10.05 MB）：

| 类别 | Precision | Recall | mAP@50 | mAP@50-95 |
| :--- | :---: | :---: | :---: | :---: |
| `0: zh_sub`（中文字幕） | 96.6% | 97.6% | **98.9%** | 81.6% |
| `1: other_sub`（外文字幕） | 90.0% | 94.9% | **95.6%** | 73.1% |

## 项目结构

```text
SubVeil/
├── README.md              # 简体中文说明文档（默认）
├── README_en.md           # English documentation
├── docs/assets/           # 效果对比图与界面预览图
├── data/                  # 数据集存放目录（已由 Git 忽略，详见 data/README.md）
├── training/              # 模型训练、评估、ONNX 导出与离线流式视频推理
│   ├── configs/           # YAML 训练超参配置
│   ├── train.py           # 命令行训练入口
│   ├── evaluate.py        # 按类别验证评估脚本
│   ├── export.py          # ONNX 导出与推理测速脚本
│   ├── detector.py        # ONNX Runtime 推理封装
│   ├── stream_tracker.py  # 因果流式字幕跟踪与外文避让裁剪
│   ├── video_infer.py     # 离线视频流标注验证脚本
│   └── requirements.txt
└── desktop/               # Windows 桌面端实时截屏与遮挡客户端（.NET 7 / WPF + Win32）
    ├── Core/              # WGC 捕获、DirectML 推理、因果流式跟踪、配置持久化
    ├── UI/                # 主控面板、无闪烁原生遮罩层、系统托盘
    └── build_release.ps1  # 一键打包单文件 SubVeil.exe
```

## 快速开始

1. **直接下载使用（推荐）**：前往 [Releases](https://github.com/KaguraChen/SubVeil/releases) 下载压缩包（内含 `SubVeil.exe` 与 `best.onnx`），解压到同一目录后双击 `SubVeil.exe` 即可运行（Windows 需安装 [.NET 7 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/7.0)）。
2. **从源码编译桌面端**：参考 [desktop/README.md](desktop/README.md)。
3. **准备自定义数据集**：参考 [data/README.md](data/README.md)。
4. **自行训练与导出模型**：参考 [training/README.md](training/README.md)。

---

## 致谢

本项目的数据处理、模型训练调优、流式跟踪算法与 Windows 桌面客户端开发过程均由 **Gemini** 协助完成。
