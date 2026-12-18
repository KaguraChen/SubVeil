# SubVeil

<p align="center">
  <b>面向外语听力训练的实时中文字幕自动检测与流式跟随遮挡工具（Windows + Android）。</b><br/>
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

* **跨端开箱即用（Windows + Android）**：
  * **Windows 桌面端（完整版 · 含离线视频处理）**：单文件 `SubVeil.exe` + `best.onnx`，支持实时屏幕遮挡 + **离线视频预览、片段动态测试与原码率完整视频导出**；
  * **Windows 桌面端（纯实时版）**：仅保留实时屏幕/窗口遮挡，无需 FFmpeg；
  * **Android 手机端（实时遮挡）**：单个 `23 MB` 安装包（已内置 `best.onnx`），兼容 Android 8.0 ~ Android 15+，横竖屏与挖孔屏自适应。
* **离线视频处理工作台（Windows 完整版）**：
  * 支持拖入 `MP4 / MKV / MOV / AVI / WebM` 等本地视频，拖动时间轴毫秒级实时预览遮挡效果（支持「遮挡效果 / 左右对比 / 原画面」切换）；
  * 支持任选起点与时长（5s / 10s / 15s / 30s）**先导出短片段播放验看动态效果**，满意后再处理完整视频；
  * 自动匹配源视频编码（H.264 / HEVC）与目标码率、优先 **NVENC** 硬件编码、音轨无损直拷（`-c:a copy`），保证输出体积与画质基本不变。
* **全平台画面通用**：直接捕获屏幕或指定播放器/应用（PotPlayer、mpv、MX Player、B 站、YouTube、游戏剧情等），不依赖外挂字幕文件。
* **无闪烁透视捕获与实心遮罩**：
  * Windows 基于 WGC + D3D11 GPU 裁剪与 `WDA_EXCLUDEFROMCAPTURE` 原生遮罩层；
  * Android 14+ 支持「单应用捕获」天然过滤悬浮层实现零闪烁，配合紧贴字幕的独立实心贴片池（绕过系统防劫持强制半透明限制），Android 8~13 自动启用全屏兼容模式。
* **硬件加速低延迟**：
  * Windows 支持 DirectML GPU 加速（RTX 3060 实测约 **6~7 ms / 帧**，显存约 **167 MB**）；
  * Android 支持 ONNX Runtime **XNNPACK（ARM NEON）** 硬件加速，自动回退 CPU。
* **双语精准避让**：显式区分 `zh_sub` 与 `other_sub`，并在流式跟踪阶段对外文字幕区域做边界裁剪，确保只遮中文、不压日/英文字幕。
* **逐字渐出跟随**：训练集涵盖动漫整句字幕、视觉小说/游戏逐字渐出字幕与 1~4 字短字幕合成样本，配合因果流式跟踪与向右生长前瞻平滑，跟随扩展流畅稳定。
* **丰富遮罩与便捷交互**：支持**毛玻璃实时模糊 / 纯色遮罩 / 绿框调试**三种样式、手动输入 **1~60 FPS** 检测帧率；桌面端支持 `Ctrl + Shift + H` 开关与按住 `Alt` 透视偷看，手机端支持**直接长按遮罩条 / 边缘悬浮球偷看**与**下拉快捷磁贴**。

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
├── desktop/               # Windows 桌面端实时截屏与遮挡客户端（.NET 7 / WPF + Win32）
│   ├── Core/              # WGC 捕获、DirectML 推理、因果流式跟踪、配置持久化
│   ├── UI/                # 主控面板、无闪烁原生遮罩层、系统托盘
│   └── build_release.ps1  # 一键打包单文件 SubVeil.exe
└── android/               # Android 手机端实时截屏与遮挡客户端（Kotlin / Jetpack Compose）
    ├── app/src/main/      # ONNX Runtime (XNNPACK)、因果跟踪、独立实心贴片遮罩、悬浮球与快捷磁贴
    └── build_release.ps1  # 一键运行单测并打包 Release APK
```

## 快速开始

1. **直接下载使用（推荐）**：前往 [Releases](https://github.com/KaguraChen/SubVeil/releases) 按需选择对应版本：
   - **Windows 完整版（含离线视频处理）**：下载 `SubVeil-v1.2.0-win-x64-with-video.zip`（含 `SubVeil.exe` + `best.onnx`），解压到同一目录运行（需 [.NET 7 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/7.0)；使用离线视频处理需系统 PATH 或同目录存在 `ffmpeg` / `ffprobe`）。
   - **Windows 纯实时版（不含离线视频处理）**：下载 `SubVeil-v1.2.0-win-x64-live-only.zip`（含 `SubVeil.exe` + `best.onnx`），仅做实时屏幕遮挡，无需 FFmpeg。
   - **Android 手机版（仅实时遮挡）**：下载 `SubVeil-v1.2.0-android-live-only.apk`（已内置模型）直接安装；Android 14+ 推荐在共享弹窗中选择「单个应用」以启用零闪烁模式。
   - **独立模型权重**：下载 `SubVeil-v1.2.0-yolo11n-best.onnx` 用于自行编译或二次开发。
2. **从源码编译桌面端 / 安卓端**：分别参考 [desktop/README.md](desktop/README.md) 与 [android/README.md](android/README.md)。
3. **准备自定义数据集与训练模型**：分别参考 [data/README.md](data/README.md) 与 [training/README.md](training/README.md)。

---

## 致谢

本项目的数据处理、模型训练调优、流式跟踪算法以及 Windows / Android 双端客户端开发过程均由 **Gemini** 协助完成。
