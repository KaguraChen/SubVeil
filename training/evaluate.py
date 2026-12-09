"""Evaluate a trained SubVeil model on the validation split and print per-class metrics."""

from __future__ import annotations

import argparse
from pathlib import Path

from ultralytics import YOLO

from common import REPO_ROOT, prepare_dataset_yaml, resolve_repo_path

DEFAULT_DATA = REPO_ROOT / "data" / "dataset" / "dataset.yaml"


def parse_args() -> argparse.Namespace:
    parser = argparse.ArgumentParser(description="Evaluate SubVeil YOLO subtitle detector")
    parser.add_argument("--weights", type=Path, required=True, help="Path to best.pt or best.onnx")
    parser.add_argument("--data", type=Path, default=DEFAULT_DATA, help="Path to dataset.yaml")
    parser.add_argument("--imgsz", type=int, default=960, help="Inference image width")
    parser.add_argument("--batch", type=int, default=32, help="Validation batch size")
    parser.add_argument("--device", type=str, default="3", help="CUDA device ID or cpu")
    parser.add_argument("--conf", type=float, default=0.25, help="Confidence threshold for metrics")
    return parser.parse_args()


def main() -> None:
    args = parse_args()
    data_yaml = prepare_dataset_yaml(resolve_repo_path(args.data))
    model = YOLO(str(resolve_repo_path(args.weights)))
    metrics = model.val(
        data=str(data_yaml),
        imgsz=args.imgsz,
        rect=True,
        batch=args.batch,
        device=args.device,
        conf=args.conf,
        plots=True,
    )

    names = metrics.names
    print("\n=== SubVeil Validation Summary ===")
    print(f"  Overall mAP@50:    {metrics.box.map50:.4f}")
    print(f"  Overall mAP@50-95: {metrics.box.map:.4f}")
    for i, cid in enumerate(metrics.box.ap_class_index):
        p, r, ap50, ap = metrics.box.class_result(i)
        print(
            f"  Class {cid} ({names[int(cid)]:9s}): "
            f"P={p:.4f}  R={r:.4f}  mAP@50={ap50:.4f}  mAP@50-95={ap:.4f}"
        )


if __name__ == "__main__":
    main()
