# SubVeil 桌面端实时遮挡客户端

<p align="center">
  <b>简体中文</b> | <a href="README_en.md">English</a>
</p>

---

Windows 桌面端实时中文字幕检测与渐进遮挡工具（单文件 `SubVeil.exe` + `best.onnx` 模型文件即可运行）。

<p align="center">
  <img src="../docs/assets/ui-preview.png" alt="SubVeil 桌面端界面" width="340" />
</p>

## 核心特性

* **极简双文件运行**：只需将 `SubVeil.exe` 与 `best.onnx` 放在同一目录即可双击运行（自动识别加载模型）。
* **DirectML GPU 硬件加速**：内置 ONNX Runtime DirectML 后端，支持 NVIDIA / AMD / Intel 显卡加速（RTX 3060 实测约 6~7 ms，显存占用约 167 MB），双显卡笔记本自动优先选用独立显卡，无 GPU 时自动回退 CPU。
* **自定义检测帧率**：支持手动输入 `1~60` FPS 任意整数帧率（并附带 `5` / `15` / `30` FPS 快捷预设），实时生效。
* **无闪烁 WGC 捕获与原生遮罩**：基于 Windows Graphics Capture（WGC + D3D11 底部 ROI 裁剪）与 `WDA_EXCLUDEFROMCAPTURE` 原生 Win32/GDI 遮罩窗口，截屏自动穿透遮罩本身，彻底消除自遮挡闪烁。
* **三种遮罩外观**：
  * **毛玻璃模糊**：基于底层真实画面像素做多尺度三通分离高斯近似模糊，彻底虚化文字同时自然融入番剧色调；
  * **纯色遮罩**：支持多款低饱和深色色板、不透明度与圆角半径调节；
  * **绿框调试**：实时查看检测框边界，便于微调效果。
* **因果流式跟踪**：双阈值迟滞防误检跳框、基于像素变化检测的防闪烁保持、逐字渐出前瞻平滑、以及外文字幕（`other_sub`）防压行裁剪。
* **便捷热键与系统托盘**：
  * `Ctrl + Shift + H`：全局一键开始/停止遮挡；
  * 按住 `Alt`（可在界面改选右 Alt / `` ` `` / `F8` / 鼠标中键）：松手前临时隐藏遮罩偷看字幕。
* **离线视频遮挡工作台（内置预览与原码率导出）**：
  * 点击主面板 **「视频处理」** 打开独立工作台，支持拖入 MP4 / MKV / MOV / AVI / WebM 视频文件；
  * 拖动进度条可**实时预览单帧遮挡效果**（支持「遮挡效果 / 左右对比 / 原画面」切换，调模糊强度、不透明度、圆角、色板、底部区域即时刷新）；
  * 支持任选起点与时长（5s / 10s / 15s / 30s）**生成测试片段并自动播放验看动态效果**；
  * 确认满意后导出完整视频：自动匹配源编码（H.264 / HEVC）与目标码率、优先调用 **NVENC** 硬件编码、音轨无损直拷（`-c:a copy`），保证输出体积与画质与原视频基本一致；若未安装 FFmpeg，实时遮挡不受影响，进入视频处理界面时可直接点击 **「一键内置安装」** 将 `ffmpeg.exe` 与 `ffprobe.exe` 下载解压到程序本地目录。

## 从源码编译

需要 Windows x64 环境下的 **.NET 7.0 SDK**：

```powershell
cd desktop
.\build_release.ps1
```

构建产物输出在 `desktop/dist/SubVeil.exe`（已内嵌 ONNX Runtime、DirectML 与 WGC 组件，依赖 Windows .NET 7 Desktop Runtime）。
