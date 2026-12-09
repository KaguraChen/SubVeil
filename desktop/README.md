# SubVeil Desktop Client / 桌面端实时遮挡客户端

[English](#english) | [简体中文](#简体中文)

---

## English

> Status: Planned (Phase 2 — to be implemented after model training and validation).

### Planned Architecture

1. **Low-latency Capture**: Windows Graphics Capture (WGC) capturing only the bottom 35% region of the screen or target window.
2. **Self-Occlusion Prevention**: Transparent click-through overlay configured with `WDA_EXCLUDEFROMCAPTURE` so the detector always sees raw subtitles underneath the mask.
3. **Fast Local Inference**: `ONNX Runtime` (DirectML / CUDA / CPU) running the exported `best.onnx` (`[1, 3, 256, 960]`).
4. **Progressive Tracking & Smoothing**:
   * Immediate expansion on newly appearing or progressively growing subtitles (with dynamic lookahead padding along the growth edge).
   * Configurable cooldown before fading out to eliminate flicker.
   * Global hotkey to temporarily peek under the mask.

---

## 简体中文

> 状态：规划中（第二阶段，待服务器端模型训练与效果验证完成后开发）。

### 计划架构

1. **极低延迟截屏**：基于 Windows Graphics Capture (WGC)，仅截取屏幕或目标窗口底部 35% 区域。
2. **防自我遮挡死循环**：置顶透明鼠标穿透遮罩窗口启用 `WDA_EXCLUDEFROMCAPTURE`，截屏自动透视底层原始字幕。
3. **本地高速推理**：通过 `ONNX Runtime`（DirectML / CUDA / CPU）加载导出的 `best.onnx`（`[1, 3, 256, 960]`）。
4. **流式跟随与防闪烁平滑**：
   * 字幕新出现或逐字变宽时零延迟扩张，并在生长方向自动预留前瞻余量；
   * 消失时延迟 200~300ms 平滑收回，杜绝闪烁；
   * 支持全局快捷键临时隐藏遮罩，方便听不懂时快速偷看。
