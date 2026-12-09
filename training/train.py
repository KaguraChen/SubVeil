"""Train the SubVeil Chinese/foreign subtitle detector using Ultralytics YOLO."""

from __future__ import annotations

import argparse
from pathlib import Path
from typing import Any

import yaml
from ultralytics import YOLO

REPO_ROOT = Path(__file__).resolve().parent.parent
DEFAULT_CONFIG = REPO_ROOT / "training" / "configs" / "yolo11n_bottom35.yaml"


def load_config(config_path: Path) -> dict[str, Any]:
    with config_path.open("r", encoding="utf-8") as f:
        return yaml.safe_load(f)


def resolve_repo_path(path_str: str) -> Path:
    p = Path(path_str)
    return p if p.is_absolute() else (REPO_ROOT / p).resolve()


def resolve_model_path(model_str: str) -> str:
    """Resolve local weight file (repo root or training/weights/) before falling back to Ultralytics download."""
    p = Path(model_str)
    if p.is_absolute() and p.exists():
        return str(p)
    for cand in (REPO_ROOT / p, REPO_ROOT / "training" / "weights" / p.name):
        if cand.exists():
            return str(cand.resolve())
    return model_str


def validate_dataset(data_yaml: Path) -> None:
    if not data_yaml.exists():
        raise FileNotFoundError(f"Dataset YAML not found: {data_yaml}")

    cfg = yaml.safe_load(data_yaml.read_text(encoding="utf-8"))
    base_dir = (data_yaml.parent / cfg.get("path", ".")).resolve()
    train_dir = base_dir / cfg["train"]
    val_dir = base_dir / cfg["val"]

    if not train_dir.exists() or not val_dir.exists():
        raise FileNotFoundError(
            f"Dataset image folders missing.\n  train: {train_dir}\n  val:   {val_dir}"
        )

    n_train = len(list(train_dir.glob("*.jpg"))) + len(list(train_dir.glob("*.png")))
    n_val = len(list(val_dir.glob("*.jpg"))) + len(list(val_dir.glob("*.png")))
    print(f"[SubVeil] Dataset verified: {data_yaml}")
    print(f"[SubVeil]   train images: {n_train} ({train_dir})")
    print(f"[SubVeil]   val images:   {n_val} ({val_dir})")
    print(f"[SubVeil]   classes:      {cfg.get('names')}")
    if n_train == 0 or n_val == 0:
        raise RuntimeError("Train or validation image directory is empty.")


def parse_args() -> argparse.Namespace:
    parser = argparse.ArgumentParser(description="Train SubVeil YOLO subtitle detector")
    parser.add_argument(
        "--config", type=Path, default=DEFAULT_CONFIG, help="Path to YAML training config"
    )
    parser.add_argument("--model", type=str, default=None, help="Override base model (e.g. yolo11s.pt)")
    parser.add_argument("--device", type=str, default=None, help="Override CUDA device (e.g. 0 or 3)")
    parser.add_argument("--batch", type=int, default=None, help="Override batch size")
    parser.add_argument("--epochs", type=int, default=None, help="Override total epochs")
    parser.add_argument("--name", type=str, default=None, help="Override run name")
    parser.add_argument("--resume", type=str, default=None, help="Path to last.pt to resume training")
    parser.add_argument("--no-export", action="store_true", help="Skip ONNX export after training")
    return parser.parse_args()


def main() -> None:
    args = parse_args()
    cfg = load_config(args.config)

    # Apply CLI overrides
    if args.model is not None:
        cfg["model"] = args.model
    if args.device is not None:
        cfg["device"] = args.device
    if args.batch is not None:
        cfg["batch"] = args.batch
    if args.epochs is not None:
        cfg["epochs"] = args.epochs
    if args.name is not None:
        cfg["name"] = args.name

    data_yaml = resolve_repo_path(cfg["data"])
    project_dir = resolve_repo_path(cfg["project"])
    validate_dataset(data_yaml)

    if args.resume:
        print(f"[SubVeil] Resuming training from {args.resume}")
        model = YOLO(args.resume)
        model.train(resume=True)
        run_dir = Path(model.trainer.save_dir)
    else:
        train_kwargs = {
            "data": str(data_yaml),
            "project": str(project_dir),
            "name": cfg["name"],
            "device": str(cfg["device"]),
            "epochs": int(cfg["epochs"]),
            "patience": int(cfg["patience"]),
            "batch": int(cfg["batch"]),
            "workers": int(cfg["workers"]),
            "optimizer": cfg.get("optimizer", "auto"),
            "cos_lr": bool(cfg.get("cos_lr", True)),
            "amp": bool(cfg.get("amp", True)),
            "seed": int(cfg.get("seed", 42)),
            "imgsz": int(cfg["imgsz"]),
            "rect": bool(cfg.get("rect", True)),
            "fliplr": float(cfg.get("fliplr", 0.0)),
            "flipud": float(cfg.get("flipud", 0.0)),
            "degrees": float(cfg.get("degrees", 0.0)),
            "shear": float(cfg.get("shear", 0.0)),
            "perspective": float(cfg.get("perspective", 0.0)),
            "scale": float(cfg.get("scale", 0.35)),
            "translate": float(cfg.get("translate", 0.10)),
            "hsv_h": float(cfg.get("hsv_h", 0.015)),
            "hsv_s": float(cfg.get("hsv_s", 0.40)),
            "hsv_v": float(cfg.get("hsv_v", 0.40)),
            "mosaic": float(cfg.get("mosaic", 0.25)),
            "close_mosaic": int(cfg.get("close_mosaic", 15)),
            "erasing": float(cfg.get("erasing", 0.10)),
        }

        model_source = resolve_model_path(cfg["model"])
        print(f"[SubVeil] Loading base model: {model_source}")
        model = YOLO(model_source)
        model.train(**train_kwargs)
        run_dir = Path(model.trainer.save_dir)

    best_pt = run_dir / "weights" / "best.pt"
    print(f"[SubVeil] Training finished. Best checkpoint: {best_pt}")

    if not args.no_export and cfg.get("export_onnx", True) and best_pt.exists():
        exp_h = int(cfg.get("export_height", 256))
        exp_w = int(cfg.get("export_width", 960))
        opset = int(cfg.get("export_opset", 17))
        print(f"[SubVeil] Exporting ONNX ({exp_h}x{exp_w}, opset={opset})...")
        best_model = YOLO(str(best_pt))
        onnx_path = best_model.export(
            format="onnx",
            imgsz=[exp_h, exp_w],
            simplify=True,
            dynamic=False,
            opset=opset,
        )
        print(f"[SubVeil] Exported ONNX model: {onnx_path}")


if __name__ == "__main__":
    main()
