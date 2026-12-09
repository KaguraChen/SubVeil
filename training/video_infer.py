"""Run causal 5-FPS streaming Chinese subtitle detection & tracking on video files.

Annotates ONLY Chinese subtitles (`zh_sub`) while guaranteeing zero overlap with
detected foreign subtitles (`other_sub`), smoothing jitter, filtering 1-frame jump
glitches, and smoothly following progressively revealed (typewriter) subtitles.
"""

from __future__ import annotations

import argparse
import json
import shutil
import subprocess
import time
from dataclasses import asdict
from pathlib import Path

import cv2
import numpy as np

from detector import SubtitleDetector
from stream_tracker import OutputBox, SubtitleStreamTracker, TrackerConfig

REPO_ROOT = Path(__file__).resolve().parent.parent
VIDEO_EXTS = {".mp4", ".mkv", ".avi", ".mov", ".flv", ".ts", ".webm"}


def find_ffmpeg() -> str | None:
    """Locate a working ffmpeg executable for lossless audio remuxing."""
    for cand in (
        shutil.which("ffmpeg"),
        "/data3/zlc/anaconda3/envs/torch/bin/ffmpeg",
        "/usr/bin/ffmpeg",
    ):
        if not cand or not Path(cand).exists():
            continue
        try:
            r = subprocess.run([cand, "-version"], capture_output=True, timeout=5)
            if r.returncode == 0:
                return cand
        except Exception:
            continue
    return None


def draw_boxes(frame: np.ndarray, boxes: list[OutputBox], mode: str = "box") -> np.ndarray:
    """Render Chinese subtitle boxes (`box` for transparent review, `mask` for solid cover)."""
    if not boxes:
        return frame

    if mode == "mask":
        for b in boxes:
            x1, y1, x2, y2 = int(round(b.x1)), int(round(b.y1)), int(round(b.x2)), int(round(b.y2))
            cv2.rectangle(frame, (x1, y1), (x2, y2), (18, 18, 24), thickness=-1)
            cv2.rectangle(frame, (x1, y1), (x2, y2), (60, 60, 72), thickness=1)
        return frame

    # Review box mode: light translucent green tint + crisp border so text stays legible for audit
    overlay = frame.copy()
    for b in boxes:
        x1, y1, x2, y2 = int(round(b.x1)), int(round(b.y1)), int(round(b.x2)), int(round(b.y2))
        cv2.rectangle(overlay, (x1, y1), (x2, y2), (40, 230, 90), thickness=-1)
    cv2.addWeighted(overlay, 0.14, frame, 0.86, 0.0, dst=frame)

    for b in boxes:
        x1, y1, x2, y2 = int(round(b.x1)), int(round(b.y1)), int(round(b.x2)), int(round(b.y2))
        color = (0, 240, 80) if not b.coasted else (0, 210, 180)
        cv2.rectangle(frame, (x1, y1), (x2, y2), color, thickness=3)
    return frame


def save_preview_sheet(snapshots: list[tuple[str, np.ndarray]], out_path: Path, cols: int = 2) -> None:
    if not snapshots:
        return
    tile_w, tile_h = 640, 160
    rows = (len(snapshots) + cols - 1) // cols
    canvas = np.zeros((rows * (tile_h + 24), cols * tile_w, 3), dtype=np.uint8)
    for idx, (label, roi_vis) in enumerate(snapshots):
        r, c = divmod(idx, cols)
        y0, x0 = r * (tile_h + 24), c * tile_w
        cv2.putText(canvas, label, (x0 + 8, y0 + 17), cv2.FONT_HERSHEY_SIMPLEX, 0.52, (230, 230, 230), 1)
        canvas[y0 + 24 : y0 + 24 + tile_h, x0 : x0 + tile_w] = cv2.resize(roi_vis, (tile_w, tile_h))
    cv2.imwrite(str(out_path), canvas)


def process_video(
    video_path: Path,
    output_dir: Path,
    detector: SubtitleDetector,
    detect_fps: float = 5.0,
    mode: str = "box",
    ffmpeg_bin: str | None = None,
    max_seconds: float | None = None,
) -> dict:
    t0 = time.perf_counter()
    cap = cv2.VideoCapture(str(video_path))
    if not cap.isOpened():
        raise RuntimeError(f"Cannot open video: {video_path}")

    w = int(cap.get(cv2.CAP_PROP_FRAME_WIDTH))
    h = int(cap.get(cv2.CAP_PROP_FRAME_HEIGHT))
    fps = float(cap.get(cv2.CAP_PROP_FPS) or 24.0)
    total_frames = int(cap.get(cv2.CAP_PROP_FRAME_COUNT) or 0)
    if max_seconds is not None and max_seconds > 0:
        total_frames = min(total_frames, int(round(max_seconds * fps)))

    y_offset = int(round(h * (1.0 - detector.roi_bottom_ratio)))
    tracker = SubtitleStreamTracker(w, h, y_offset, TrackerConfig())

    output_dir.mkdir(parents=True, exist_ok=True)
    suffix = "_masked" if mode == "mask" else "_zh_boxed"
    final_out = output_dir / f"{video_path.stem}{suffix}.mp4"
    tmp_video = output_dir / f".tmp_{video_path.stem}{suffix}.mp4" if ffmpeg_bin else final_out

    writer = cv2.VideoWriter(str(tmp_video), cv2.VideoWriter_fourcc(*"mp4v"), fps, (w, h))
    if not writer.isOpened():
        cap.release()
        raise RuntimeError(f"Cannot open VideoWriter for {tmp_video}")

    # Run detection at exact target detect_fps (default 5.0 Hz)
    detect_interval = 1.0 / max(0.5, detect_fps)
    next_detect_ts = 0.0

    # Collect 12 evenly spaced preview snapshots (bottom-35% ROI with drawn boxes) for visual audit
    snap_interval = max(1, total_frames // 14)
    snapshots: list[tuple[str, np.ndarray]] = []

    frame_idx = 0
    frames_with_zh = 0
    det_time_ms = 0.0

    while True:
        ok, frame = cap.read()
        if not ok:
            break
        if max_seconds is not None and max_seconds > 0 and frame_idx >= total_frames:
            break

        ts = frame_idx / fps
        if ts + 1e-6 >= next_detect_ts:
            td0 = time.perf_counter()
            dets, roi_bgr, _ = detector.detect(frame)
            det_time_ms += (time.perf_counter() - td0) * 1000.0
            boxes = tracker.update(dets, roi_bgr, ts)
            next_detect_ts += detect_interval
        else:
            boxes = tracker.get_boxes(ts, count_emitted=False)

        if boxes:
            frames_with_zh += 1
            draw_boxes(frame, boxes, mode=mode)

        writer.write(frame)

        # Capture visual audit snapshots where boxes are visible (plus a few spaced frames)
        if len(snapshots) < 12 and frame_idx > int(fps * 15) and frame_idx % snap_interval == 0:
            roi_vis = frame[y_offset:, :].copy()
            snapshots.append((f"t={ts:6.1f}s | boxes={len(boxes)}", roi_vis))

        frame_idx += 1
        if frame_idx % 3000 == 0 or frame_idx == total_frames:
            elapsed = time.perf_counter() - t0
            pct = 100.0 * frame_idx / max(1, total_frames)
            print(
                f"  [{video_path.name[:32]}] {frame_idx}/{total_frames} ({pct:5.1f}%) "
                f"| {frame_idx / max(0.1, elapsed):5.1f} fps | det_steps={tracker.stats.detect_steps}",
                flush=True,
            )

    cap.release()
    writer.release()

    # Remux original audio track cleanly if ffmpeg is available
    audio_muxed = False
    if ffmpeg_bin and tmp_video != final_out:
        cmd = [
            ffmpeg_bin, "-y", "-loglevel", "error",
            "-i", str(tmp_video),
            "-i", str(video_path),
            "-map", "0:v:0",
            "-map", "1:a?",
            "-c:v", "copy",
            "-c:a", "copy",
            "-shortest",
            "-movflags", "+faststart",
            str(final_out),
        ]
        r = subprocess.run(cmd, capture_output=True, text=True)
        if r.returncode == 0 and final_out.exists() and final_out.stat().st_size > 1000:
            tmp_video.unlink()
            audio_muxed = True
        else:
            tmp_video.rename(final_out)

    preview_dir = output_dir / "previews"
    preview_dir.mkdir(parents=True, exist_ok=True)
    preview_path = preview_dir / f"preview_{video_path.stem[:40]}.jpg"
    save_preview_sheet(snapshots, preview_path, cols=2)

    elapsed = time.perf_counter() - t0
    avg_det_ms = det_time_ms / max(1, tracker.stats.detect_steps)
    report = {
        "input_video": video_path.name,
        "output_video": str(final_out),
        "preview_sheet": str(preview_path),
        "resolution": f"{w}x{h}",
        "video_fps": round(fps, 2),
        "detect_fps": detect_fps,
        "frames_processed": frame_idx,
        "frames_with_zh_box": frames_with_zh,
        "avg_detect_ms": round(avg_det_ms, 2),
        "total_time_sec": round(elapsed, 1),
        "audio_muxed": audio_muxed,
        "tracker_stats": asdict(tracker.stats),
    }
    print(f"[DONE] {final_out.name} ({elapsed:.1f}s, avg_det={avg_det_ms:.2f}ms, audio={audio_muxed})", flush=True)
    return report


def parse_args() -> argparse.Namespace:
    parser = argparse.ArgumentParser(description="Causal 5-FPS streaming Chinese subtitle video annotator")
    parser.add_argument("--input", type=Path, required=True, help="Input video file or directory")
    parser.add_argument("--output", type=Path, default=REPO_ROOT / "data" / "video_out", help="Output directory")
    parser.add_argument(
        "--weights",
        type=Path,
        default=REPO_ROOT / "training" / "runs" / "yolo11n_bottom35" / "weights" / "best.pt",
        help="Path to best.pt or best.onnx",
    )
    parser.add_argument("--detect-fps", type=float, default=5.0, help="Detection sample rate (frames per second)")
    parser.add_argument("--device", type=str, default="3", help="CUDA device ID or cpu")
    parser.add_argument("--mode", choices=("box", "mask"), default="box", help="box (review) or mask (solid)")
    parser.add_argument("--max-seconds", type=float, default=None, help="Optional duration cap for quick tests")
    return parser.parse_args()


def main() -> None:
    args = parse_args()
    in_path = args.input if args.input.is_absolute() else (REPO_ROOT / args.input).resolve()
    out_dir = args.output if args.output.is_absolute() else (REPO_ROOT / args.output).resolve()
    weights = args.weights if args.weights.is_absolute() else (REPO_ROOT / args.weights).resolve()

    if in_path.is_file():
        videos = [in_path]
    elif in_path.is_dir():
        videos = sorted([p for p in in_path.iterdir() if p.is_file() and p.suffix.lower() in VIDEO_EXTS])
    else:
        raise FileNotFoundError(f"Input path not found: {in_path}")

    if not videos:
        raise RuntimeError(f"No video files found in {in_path}")

    ffmpeg_bin = find_ffmpeg()
    print(f"[SubVeil] Loaded {len(videos)} video(s) | detect_fps={args.detect_fps} | device={args.device} | ffmpeg={ffmpeg_bin}")
    detector = SubtitleDetector(weights=weights, device=args.device, conf_thresh=0.25, iou_thresh=0.45)

    reports = []
    for vid in videos:
        print(f"\n=== Processing: {vid.name} ===", flush=True)
        rep = process_video(
            vid,
            out_dir,
            detector,
            detect_fps=args.detect_fps,
            mode=args.mode,
            ffmpeg_bin=ffmpeg_bin,
            max_seconds=args.max_seconds,
        )
        reports.append(rep)

    report_path = out_dir / "video_infer_report.json"
    report_path.write_text(json.dumps(reports, ensure_ascii=False, indent=2), encoding="utf-8")
    print(f"\nAll done! Summary saved to {report_path}")


if __name__ == "__main__":
    main()
