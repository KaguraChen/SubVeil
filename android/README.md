# SubVeil 安卓端实时遮挡客户端

<p align="center">
  <b>简体中文</b> | <a href="README_en.md">English</a>
</p>

---

面向外语听力训练的 Android 实时中文字幕检测与流式遮挡应用（内置 `best.onnx` 模型，兼容 Android 8.0 ~ Android 15+，横竖屏自适应）。

## 核心特性

* **开箱即用**：内置训练好的 `YOLO11n` 字幕检测模型（`best.onnx`），同时支持在手机存储中导入自定义 `.onnx` 模型。
* **硬件加速推理**：基于 ONNX Runtime Android，自动优先启用 **XNNPACK（ARM NEON SIMD）** 硬件加速并做首帧自检，不兼容机型自动安全回退 CPU。
* **智能双模式捕获 & 独立实心贴片（通用兼容）**：
  * **Android 14+ 单应用捕获（推荐，零闪烁）**：在系统录屏弹窗选择「单个应用」（如 B 站、MX Player、mpv、YouTube、PJSK 等），系统底层自动过滤悬浮遮罩层，实现零闪烁连续实时遮挡。
  * **Android 8~13 / 全屏兼容模式**：通过 1 帧边角品红探针自动识别并切换为场景变化触发的轻量避让抓帧策略。
  * **紧贴字幕的独立实心贴片池**：仅按检测到的字幕行创建独立悬浮贴片（不使用全屏 `FLAG_NOT_TOUCHABLE`），彻底避开 Android 12+ / HyperOS 防点击劫持强制半透明限制，实现真正的 **100% 不透字遮挡**，同时屏幕其余 95%+ 区域的播放器触控完全不受影响。
* **与桌面端一致的流式体验**：
  * 支持**毛玻璃模糊 / 纯色遮罩 / 绿框调试**三种样式、不透明度、模糊强度、圆角与色板调节；
  * 支持手动输入 **1~60 FPS** 检测帧率与 **5 / 10 / 15 / 30** 快捷预设；
  * 完整保留**保护外文字幕**（不压日/英文字幕）与**逐字渐出前瞻**算法；
  * 自动适配横屏全屏看番、竖屏刷视频以及挖孔/刘海屏坐标对齐。
* **手机端单手便捷交互**：
  * **直接长按遮罩条偷看**：手指按住字幕遮罩条即刻临时隐藏偷看，松手恢复；
  * **边缘悬浮控制球**：**按住**临时透视偷看字幕、**单击**暂停/恢复遮挡、**双击**返回控制面板、可拖动自动贴边；
  * **状态栏快捷磁贴 & 通知栏控制**：无需切出播放器即可一键暂停/恢复或停止。

> **说明**：受 Android 系统安全策略限制，开启了 DRM 防录屏保护（`FLAG_SECURE`）的加密视频应用会输出黑屏，无法通用遮挡；本地播放器（MX Player / mpv / VLC）、常规 B 站视频、YouTube、浏览器及游戏剧情均可正常使用。

## 从源码编译

需要 JDK 17+ 与 Android SDK（Platform 35）：

1. 将 `best.onnx` 放入 `weights/best.onnx`（或直接放入 `android/app/src/main/assets/best.onnx`）。
2. 在 `android/` 目录执行：

```powershell
# Windows PowerShell
.\build_release.ps1
```

或使用 Gradle 直接编译：

```bash
./gradlew assembleRelease
```

编译产物输出至 `android/dist/SubVeil-android-v1.0.0.apk`。
