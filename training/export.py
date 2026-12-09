"""Export a trained SubVeil PyTorch checkpoint to static ONNX and benchmark latency."""

from __future__ import annotations

import argparse
import time
from pathlib import Path

import numpy as np
import onnxruntime as ort
from ultralytics import YOLO

from common import resolve_repo_path


def parse_args() -> argparse.Namespace:
    parser = argparse.ArgumentParser(description="Export SubVeil model to ONNX and benchmark")
    parser.add_argument("--weights", type=Path, required=True, help="Path to trained best.pt")
    parser.add_argument("--height", type=int, default=256, help="Static ONNX input height")
    parser.add_argument("--width", type=int, default=960, help="Static ONNX input width")
    parser.add_argument("--opset", type=int, default=17, help="ONNX opset version")
    parser.add_argument("--device", type=str, default="3", help="CUDA device for export")
    parser.add_argument("--runs", type=int, default=100, help="Benchmark iterations")
    return parser.parse_args()


def benchmark_onnx(onnx_path: Path, height: int, width: int, runs: int) -> None:
    providers = [
        p for p in ("CUDAExecutionProvider", "CPUExecutionProvider")
        if p in ort.get_available_providers()
    ]
    sess = ort.InferenceSession(str(onnx_path), providers=providers)
    inp = sess.get_inputs()[0]
    dummy = np.random.rand(1, 3, height, width).astype(np.float32)

    # Warmup
    for _ in range(10):
        out = sess.run(None, {inp.name: dummy})

    t0 = time.perf_counter()
    for _ in range(runs):
        out = sess.run(None, {inp.name: dummy})
    avg_ms = (time.perf_counter() - t0) * 1000.0 / runs

    print(f"[ONNX] Providers:    {sess.get_providers()}")
    print(f"[ONNX] Input:        {inp.name} {inp.shape} ({inp.type})")
    print(f"[ONNX] Output shape: {[o.shape for o in out]}")
    print(f"[ONNX] Avg latency:  {avg_ms:.2f} ms/frame ({1000.0 / avg_ms:.1f} FPS)")


def main() -> None:
    args = parse_args()
    model = YOLO(str(resolve_repo_path(args.weights)))
    exported = Path(
        model.export(
            format="onnx",
            imgsz=[args.height, args.width],
            simplify=True,
            dynamic=False,
            opset=args.opset,
            device=args.device,
        )
    )
    print(f"[SubVeil] Exported ONNX: {exported}")
    benchmark_onnx(exported, args.height, args.width, args.runs)


if __name__ == "__main__":
    main()
