# SubVeil Model Training / 模型训练指南

[English](#english) | [简体中文](#简体中文)

---

## English

Server-side training, evaluation, and ONNX export pipeline for the SubVeil subtitle detector.

### 1. Environment Setup

```bash
conda create -n subveil python=3.11 -y
conda activate subveil

# Install PyTorch with CUDA support
pip install torch torchvision

# Install training & export dependencies
pip install -r training/requirements.txt
```

### 2. Training

Run from the repository root:

```bash
conda activate subveil
python training/train.py --config training/configs/yolo11n_bottom35.yaml
```

Common CLI overrides:

```bash
# Select a specific GPU (default in config is GPU 3)
python training/train.py --device 3 --batch 48

# Train a larger YOLO11s backbone
python training/train.py --model yolo11s.pt --name yolo11s_bottom35 --batch 32

# Resume an interrupted run
python training/train.py --resume training/runs/yolo11n_bottom35/weights/last.pt
```

By default, `train.py` automatically resolves pretrained weights from `training/weights/` if present and exports `best.onnx` (`[1, 3, 256, 960]`) after training finishes. Pass `--no-export` to skip export.

### 3. Evaluation

```bash
python training/evaluate.py --weights training/runs/yolo11n_bottom35/weights/best.pt --device 3
```

### 4. Standalone ONNX Export & Latency Benchmark

```bash
python training/export.py --weights training/runs/yolo11n_bottom35/weights/best.pt --device 3
```

---

## 简体中文

服务器端模型训练、按类别评估与 ONNX 导出流程。

### 1. 配置环境

```bash
conda create -n subveil python=3.11 -y
conda activate subveil

# 安装带 CUDA 支持的 PyTorch
pip install torch torchvision

# 安装训练与导出依赖
pip install -r training/requirements.txt
```

### 2. 启动训练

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

### 3. 模型评估

```bash
python training/evaluate.py --weights training/runs/yolo11n_bottom35/weights/best.pt --device 3
```

### 4. 独立导出 ONNX 与测速

```bash
python training/export.py --weights training/runs/yolo11n_bottom35/weights/best.pt --device 3
```
