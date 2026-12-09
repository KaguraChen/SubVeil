# SubVeil 模型训练与流式推理

<p align="center">
  <b>简体中文</b> | <a href="README_en.md">English</a>
</p>

---

服务器端模型训练、按类别评估、ONNX 导出以及离线视频流式跟踪验证流程。

## 1. 配置环境

```bash
conda create -n subveil python=3.11 -y
conda activate subveil

# 安装带 CUDA 支持的 PyTorch
pip install torch torchvision

# 安装训练与导出依赖
pip install -r training/requirements.txt
```

## 2. 启动训练

在项目根目录执行：

```bash
conda activate subveil
python training/train.py --config training/configs/yolo11n_bottom35.yaml
```

常用命令行参数覆盖：

```bash
# 指定显卡和批大小（配置文件默认使用 3 号卡）
python training/train.py --device 3 --batch 48

# 改用稍大的 YOLO11s 骨干网络
python training/train.py --model yolo11s.pt --name yolo11s_bottom35 --batch 32

# 从断点恢复训练
python training/train.py --resume training/runs/yolo11n_bottom35/weights/last.pt
```

`train.py` 会优先读取 `training/weights/` 下的本地预训练权重，并在训练结束后自动导出部署用的 `best.onnx`（`[1, 3, 256, 960]`）；如需跳过导出，可附加 `--no-export`。

## 3. 模型评估

```bash
python training/evaluate.py --weights training/runs/yolo11n_bottom35/weights/best.pt --device 3
```

## 4. 独立导出 ONNX 与测速

```bash
python training/export.py --weights training/runs/yolo11n_bottom35/weights/best.pt --device 3
```

## 5. 离线视频流式跟踪验证

```bash
python training/video_infer.py \
  --weights training/runs/yolo11n_bottom35/weights/best.onnx \
  --input path/to/video.mp4 \
  --output path/to/output.mp4 \
  --fps 5
```
