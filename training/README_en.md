# SubVeil Model Training & Streaming Inference

<p align="center">
  <a href="README.md">简体中文</a> | <b>English</b>
</p>

---

Server-side training, evaluation, ONNX export, and offline streaming video validation pipeline for the SubVeil subtitle detector.

## 1. Environment Setup

```bash
conda create -n subveil python=3.11 -y
conda activate subveil

# Install PyTorch with CUDA support
pip install torch torchvision

# Install training & export dependencies
pip install -r training/requirements.txt
```

## 2. Training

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

## 3. Evaluation

```bash
python training/evaluate.py --weights training/runs/yolo11n_bottom35/weights/best.pt --device 3
```

## 4. Standalone ONNX Export & Latency Benchmark

```bash
python training/export.py --weights training/runs/yolo11n_bottom35/weights/best.pt --device 3
```

## 5. Offline Streaming Video Validation

```bash
python training/video_infer.py \
  --weights training/runs/yolo11n_bottom35/weights/best.onnx \
  --input path/to/video.mp4 \
  --output path/to/output.mp4 \
  --fps 5
```
