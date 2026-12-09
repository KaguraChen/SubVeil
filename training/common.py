"""Shared helpers for SubVeil training scripts (paths, config loading, dataset checks)."""

from __future__ import annotations

from pathlib import Path
from typing import Any

import yaml

REPO_ROOT = Path(__file__).resolve().parent.parent
IMAGE_SUFFIXES = (".jpg", ".jpeg", ".png")


def resolve_repo_path(path_str: str | Path) -> Path:
    """Resolve a path relative to the repository root (absolute paths are kept as-is)."""
    p = Path(path_str)
    return p if p.is_absolute() else (REPO_ROOT / p).resolve()


def load_yaml(path: Path) -> dict[str, Any]:
    with path.open("r", encoding="utf-8") as f:
        return yaml.safe_load(f) or {}


def count_images(folder: Path) -> int:
    return sum(1 for p in folder.iterdir() if p.suffix.lower() in IMAGE_SUFFIXES)


def prepare_dataset_yaml(data_yaml: Path) -> Path:
    """Validate the dataset and write a copy of its YAML with an absolute `path`.

    Ultralytics resolves a relative `path` against the current working directory
    (or its global datasets_dir), not against the YAML file. Writing a resolved
    copy keeps `dataset.yaml` portable while making training independent of cwd.
    """
    if not data_yaml.exists():
        raise FileNotFoundError(f"Dataset YAML not found: {data_yaml}")

    cfg = load_yaml(data_yaml)
    base_dir = (data_yaml.parent / cfg.get("path", ".")).resolve()
    train_dir = base_dir / cfg["train"]
    val_dir = base_dir / cfg["val"]

    for split_dir in (train_dir, val_dir):
        if not split_dir.is_dir():
            raise FileNotFoundError(f"Dataset image folder missing: {split_dir}")

    n_train, n_val = count_images(train_dir), count_images(val_dir)
    if n_train == 0 or n_val == 0:
        raise RuntimeError(f"Empty split detected (train={n_train}, val={n_val}).")

    print(f"[SubVeil] Dataset: {data_yaml}")
    print(f"[SubVeil]   train images: {n_train}")
    print(f"[SubVeil]   val images:   {n_val}")
    print(f"[SubVeil]   classes:      {cfg.get('names')}")

    resolved_cfg = dict(cfg, path=str(base_dir))
    resolved_yaml = data_yaml.with_name(f"{data_yaml.stem}.resolved.yaml")
    resolved_yaml.write_text(
        yaml.safe_dump(resolved_cfg, allow_unicode=True, sort_keys=False), encoding="utf-8"
    )
    return resolved_yaml
