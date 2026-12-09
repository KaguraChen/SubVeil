"""Causal temporal tracker and anti-overlap smoother for streaming subtitle masking.

Solves common single-frame video inference artifacts at 5+ FPS:
  1. Spurious jump/glitch false positives -> two-tier birth confirmation + spatial band memory.
  2. Flicker / discontinuous boxes -> pixel-change-aware short-term coasting on 1-step misses.
  3. Progressive (typewriter) expansion -> row-aware track association, fast growth snapping,
     and gentle velocity lookahead/interpolation between detection steps.
  4. Foreign subtitle protection -> strict vertical clamping against tracked `other_sub` boxes
     so Chinese masks never bleed over Japanese/English subtitles.
"""

from __future__ import annotations

from dataclasses import dataclass, field

import cv2
import numpy as np

from detector import CLS_OTHER_SUB, CLS_ZH_SUB, Detection


@dataclass
class TrackerConfig:
    """Tunable parameters for causal streaming subtitle tracking."""

    # Two-tier confidence hysteresis (prevents 1-frame background glitches without adding lag)
    conf_min: float = 0.35          # Minimum confidence to consider a zh_sub candidate
    conf_instant: float = 0.68      # High-confidence in-band detections confirm immediately (0-step delay)
    conf_other: float = 0.35        # Minimum confidence for foreign subtitle protection zones
    confirm_hits: int = 2           # Consecutive hits required to confirm tentative / out-of-band boxes

    # Dropout coasting (anti-flicker) with pixel-diff scene-cut guard
    max_miss_steps: int = 1         # Max missed detection steps to hold a confirmed zh_sub track
    pixel_mae_drop_thresh: float = 16.0  # Drop immediately during a miss if box pixels changed >= MAE
    foreign_hold_steps: int = 1     # Hold foreign protection boxes for 1 step to prevent brief bleed-over

    # Geometric sanity filters inside the bottom-35% ROI
    min_box_w: float = 14.0
    min_box_h: float = 12.0
    max_box_h_ratio: float = 0.45   # Reject tall background posters/calligraphy (>45% of ROI height)
    min_cy_roi_ratio: float = 0.14  # Reject boxes hugging the very top edge of the ROI

    # Asymmetric temporal smoothing (steady height + instant progressive width expansion)
    ema_alpha_y: float = 0.30
    ema_alpha_x_steady: float = 0.35
    ema_alpha_x_expand: float = 0.95
    ema_alpha_x_shrink: float = 0.85
    shrink_reset_ratio: float = 0.72  # Snap faster when a long line is replaced by a short new line
    deadband_px: float = 3.0          # Ignore tiny sub-3px detector jitter

    # Progressive typewriter growth lookahead (for 5 FPS gaps between updates)
    growth_vel_thresh: float = 25.0   # px/s minimum horizontal velocity to trigger lookahead
    lookahead_sec: float = 0.08       # Bounded lookahead horizon on growing edge
    max_lookahead_px: float = 30.0    # Maximum extra horizontal lookahead in pixels

    # Rendering padding & strict foreign non-overlap clearance
    pad_x: float = 4.0
    pad_y: float = 1.0
    foreign_margin_px: float = 3.0    # Guaranteed minimum vertical gap from any other_sub box


@dataclass
class TrackBox:
    """Internal stateful track for one Chinese subtitle line."""

    track_id: int
    x1: float
    y1: float
    x2: float
    y2: float
    conf: float
    last_ts: float
    hits: int = 1
    misses: int = 0
    confirmed: bool = False
    vx1: float = 0.0  # Negative when growing leftward
    vx2: float = 0.0  # Positive when growing rightward
    last_patch: np.ndarray | None = None

    @property
    def w(self) -> float:
        return max(0.0, self.x2 - self.x1)

    @property
    def h(self) -> float:
        return max(0.0, self.y2 - self.y1)

    @property
    def cx(self) -> float:
        return 0.5 * (self.x1 + self.x2)

    @property
    def cy(self) -> float:
        return 0.5 * (self.y1 + self.y2)


@dataclass
class ForeignBox:
    """Short-lived tracked protection box for a foreign (`other_sub`) line."""

    x1: float
    y1: float
    x2: float
    y2: float
    conf: float
    misses: int = 0

    @property
    def cy(self) -> float:
        return 0.5 * (self.y1 + self.y2)


@dataclass
class OutputBox:
    """Final smoothed Chinese subtitle box ready for rendering."""

    track_id: int
    x1: float
    y1: float
    x2: float
    y2: float
    conf: float
    coasted: bool = False


@dataclass
class TrackerStats:
    """Diagnostics collected across a video stream for quantitative quality checks."""

    detect_steps: int = 0
    raw_zh_dets: int = 0
    raw_other_dets: int = 0
    filtered_geom: int = 0
    filtered_foreign_band: int = 0
    filtered_tentative_glitches: int = 0
    coasted_holds: int = 0
    scene_cut_drops: int = 0
    foreign_clips: int = 0
    foreign_collapsed_drops: int = 0
    emitted_zh_boxes: int = 0


def _vertical_overlap_ratio(ay1: float, ay2: float, by1: float, by2: float) -> float:
    inter = max(0.0, min(ay2, by2) - max(ay1, by1))
    min_h = max(1e-6, min(ay2 - ay1, by2 - by1))
    return inter / min_h


def _horizontal_overlap(ax1: float, ax2: float, bx1: float, bx2: float) -> float:
    return min(ax2, bx2) - max(ax1, bx1)


def _crop_patch_gray(
    roi_gray: np.ndarray, y_offset: int, x1: float, y1: float, x2: float, y2: float
) -> np.ndarray | None:
    rh, rw = roi_gray.shape[:2]
    ix1 = max(0, min(rw - 1, int(round(x1))))
    ix2 = max(ix1 + 1, min(rw, int(round(x2))))
    iy1 = max(0, min(rh - 1, int(round(y1 - y_offset))))
    iy2 = max(iy1 + 1, min(rh, int(round(y2 - y_offset))))
    patch = roi_gray[iy1:iy2, ix1:ix2]
    if patch.size == 0:
        return None
    return cv2.resize(patch, (64, 16), interpolation=cv2.INTER_AREA)


class SubtitleStreamTracker:
    """Strictly causal streaming tracker for Chinese subtitle masking."""

    def __init__(self, frame_w: int, frame_h: int, y_offset: int, cfg: TrackerConfig | None = None) -> None:
        self.frame_w = int(frame_w)
        self.frame_h = int(frame_h)
        self.y_offset = int(y_offset)
        self.roi_h = max(1, self.frame_h - self.y_offset)
        self.cfg = cfg or TrackerConfig()

        self._next_id = 1
        self._zh_tracks: list[TrackBox] = []
        self._foreign_boxes: list[ForeignBox] = []
        self._last_update_ts: float = 0.0

        # Running vertical-band priors (EMA of confirmed zh_sub and other_sub row centers)
        self._zh_band_y: float | None = None
        self._zh_band_h: float = 36.0
        self._zh_band_count: int = 0
        self._other_band_y: float | None = None
        self._other_band_count: int = 0

        self.stats = TrackerStats()

    def _is_geometrically_valid(self, d: Detection) -> bool:
        c = self.cfg
        if d.w < c.min_box_w or d.h < c.min_box_h:
            return False
        if d.h > self.roi_h * c.max_box_h_ratio:
            return False
        cy_roi = (d.cy - self.y_offset) / self.roi_h
        if cy_roi < c.min_cy_roi_ratio:
            return False
        return True

    def _is_in_zh_band(self, d: Detection) -> bool:
        if self._zh_band_y is None or self._zh_band_count < 3:
            # Before establishing a strong video band, trust lower 75% of the ROI
            cy_roi = (d.cy - self.y_offset) / self.roi_h
            return cy_roi >= 0.25
        # Allow multi-line subtitles (up to ~2.4 line heights from the running band center)
        return abs(d.cy - self._zh_band_y) <= max(2.6 * self._zh_band_h, 95.0)

    def _is_bilingual_foreign_band_conflict(self, d: Detection) -> bool:
        """Reject low-confidence zh_sub detections landing directly on a well-separated foreign row."""
        if (
            self._zh_band_y is None
            or self._other_band_y is None
            or self._zh_band_count < 5
            or self._other_band_count < 5
        ):
            return False
        sep = abs(self._zh_band_y - self._other_band_y)
        if sep < 22.0:
            return False
        dist_other = abs(d.cy - self._other_band_y)
        dist_zh = abs(d.cy - self._zh_band_y)
        return d.conf < 0.62 and dist_other < 0.35 * sep and dist_zh > 0.65 * sep

    def _update_foreign_boxes(self, other_dets: list[Detection]) -> None:
        matched_prev: set[int] = set()
        next_foreign: list[ForeignBox] = []

        for d in other_dets:
            if d.conf < self.cfg.conf_other or not self._is_geometrically_valid(d):
                continue
            # Match to previous foreign box on the same row for smooth vertical edges
            best_i = -1
            best_score = 0.0
            for i, fb in enumerate(self._foreign_boxes):
                if i in matched_prev:
                    continue
                v_ov = _vertical_overlap_ratio(d.y1, d.y2, fb.y1, fb.y2)
                if v_ov >= 0.45 and _horizontal_overlap(d.x1, d.x2, fb.x1, fb.x2) > -40.0:
                    if v_ov > best_score:
                        best_score = v_ov
                        best_i = i
            if best_i >= 0:
                matched_prev.add(best_i)
                fb = self._foreign_boxes[best_i]
                next_foreign.append(
                    ForeignBox(
                        x1=min(d.x1, 0.7 * d.x1 + 0.3 * fb.x1),
                        y1=0.6 * d.y1 + 0.4 * fb.y1,
                        x2=max(d.x2, 0.7 * d.x2 + 0.3 * fb.x2),
                        y2=0.6 * d.y2 + 0.4 * fb.y2,
                        conf=d.conf,
                        misses=0,
                    )
                )
            else:
                next_foreign.append(ForeignBox(d.x1, d.y1, d.x2, d.y2, d.conf, misses=0))

            # Update running foreign vertical band prior
            if d.conf >= 0.55:
                if self._other_band_y is None:
                    self._other_band_y = d.cy
                else:
                    self._other_band_y = 0.92 * self._other_band_y + 0.08 * d.cy
                self._other_band_count += 1

        # Briefly hold unmatched high-confidence foreign boxes so a 1-frame miss doesn't cause overlap
        for i, fb in enumerate(self._foreign_boxes):
            if i not in matched_prev and fb.misses < self.cfg.foreign_hold_steps and fb.conf >= 0.50:
                next_foreign.append(
                    ForeignBox(fb.x1, fb.y1, fb.x2, fb.y2, fb.conf * 0.85, misses=fb.misses + 1)
                )
        self._foreign_boxes = next_foreign

    def _match_score(self, trk: TrackBox, det: Detection) -> float:
        """Subtitle-row-aware association score (handles progressive typewriter horizontal growth)."""
        v_ov = _vertical_overlap_ratio(trk.y1, trk.y2, det.y1, det.y2)
        cy_dist = abs(trk.cy - det.cy)
        min_h = max(12.0, min(trk.h, det.h))
        if v_ov < 0.45 and cy_dist > 0.60 * min_h:
            return -1.0

        h_ov = _horizontal_overlap(trk.x1, trk.x2, det.x1, det.x2)
        left_close = abs(det.x1 - trk.x1) <= 45.0
        center_close = abs(det.cx - trk.cx) <= 85.0
        if h_ov <= -20.0 and not left_close and not center_close:
            return -1.0

        # Favor strong vertical alignment + shared left anchor / horizontal overlap
        h_ratio = max(0.0, h_ov) / max(1.0, min(trk.w, det.w))
        anchor_bonus = 0.4 if left_close else (0.25 if center_close else 0.0)
        return v_ov + 0.6 * h_ratio + anchor_bonus - 0.002 * cy_dist

    def _update_matched_track(
        self, trk: TrackBox, det: Detection, roi_gray: np.ndarray, ts: float
    ) -> None:
        c = self.cfg
        dt = max(0.05, ts - trk.last_ts)

        # Estimate horizontal growth velocity before updating edges
        dx2 = det.x2 - trk.x2
        dx1 = det.x1 - trk.x1
        # Only track rightward growth if box is expanding significantly and not a sudden full-sentence swap
        if dx2 > c.deadband_px and det.w >= trk.w * 0.95:
            inst_vx2 = dx2 / dt
            trk.vx2 = 0.6 * inst_vx2 + 0.4 * trk.vx2 if trk.vx2 > 0 else inst_vx2
        else:
            trk.vx2 *= 0.25  # Decay velocity quickly once typing stops

        if dx1 < -c.deadband_px and det.w >= trk.w * 0.95:
            inst_vx1 = dx1 / dt
            trk.vx1 = 0.6 * inst_vx1 + 0.4 * trk.vx1 if trk.vx1 < 0 else inst_vx1
        else:
            trk.vx1 *= 0.25

        # Asymmetric horizontal update: instant expand, steady EMA, fast reset on new shorter sentence
        is_new_shorter = det.w < trk.w * c.shrink_reset_ratio

        if det.x1 < trk.x1 - c.deadband_px:
            trk.x1 = c.ema_alpha_x_expand * det.x1 + (1.0 - c.ema_alpha_x_expand) * trk.x1
        elif is_new_shorter:
            trk.x1 = c.ema_alpha_x_shrink * det.x1 + (1.0 - c.ema_alpha_x_shrink) * trk.x1
        elif abs(det.x1 - trk.x1) > c.deadband_px:
            trk.x1 = c.ema_alpha_x_steady * det.x1 + (1.0 - c.ema_alpha_x_steady) * trk.x1

        if det.x2 > trk.x2 + c.deadband_px:
            trk.x2 = c.ema_alpha_x_expand * det.x2 + (1.0 - c.ema_alpha_x_expand) * trk.x2
        elif is_new_shorter:
            trk.x2 = c.ema_alpha_x_shrink * det.x2 + (1.0 - c.ema_alpha_x_shrink) * trk.x2
        elif abs(det.x2 - trk.x2) > c.deadband_px:
            trk.x2 = c.ema_alpha_x_steady * det.x2 + (1.0 - c.ema_alpha_x_steady) * trk.x2

        # Smooth vertical edges to eliminate wobble
        if abs(det.y1 - trk.y1) > c.deadband_px:
            trk.y1 = c.ema_alpha_y * det.y1 + (1.0 - c.ema_alpha_y) * trk.y1
        if abs(det.y2 - trk.y2) > c.deadband_px:
            trk.y2 = c.ema_alpha_y * det.y2 + (1.0 - c.ema_alpha_y) * trk.y2

        trk.conf = 0.7 * det.conf + 0.3 * trk.conf
        trk.hits += 1
        trk.misses = 0
        trk.last_ts = ts
        trk.last_patch = _crop_patch_gray(roi_gray, self.y_offset, trk.x1, trk.y1, trk.x2, trk.y2)

        if not trk.confirmed and (trk.hits >= c.confirm_hits or det.conf >= c.conf_instant):
            trk.confirmed = True

    def _clip_against_foreign(
        self, x1: float, y1: float, x2: float, y2: float
    ) -> tuple[float, float, float, float] | None:
        """Strictly clamp a zh_sub box so it NEVER overlaps any tracked foreign (`other_sub`) box."""
        margin = self.cfg.foreign_margin_px
        clipped = False
        z_cy = 0.5 * (y1 + y2)

        for fb in self._foreign_boxes:
            # Check horizontal proximity / overlap
            if _horizontal_overlap(x1, x2, fb.x1, fb.x2) <= -8.0:
                continue
            # Check if vertical clearance is violated
            if y2 > fb.y1 - margin and y1 < fb.y2 + margin:
                if z_cy <= fb.cy:
                    # Chinese line is above foreign line -> clamp bottom edge upward
                    new_y2 = min(y2, fb.y1 - margin)
                    if new_y2 < y2:
                        y2 = new_y2
                        clipped = True
                else:
                    # Chinese line is below foreign line -> clamp top edge downward
                    new_y1 = max(y1, fb.y2 + margin)
                    if new_y1 > y1:
                        y1 = new_y1
                        clipped = True

        if clipped:
            self.stats.foreign_clips += 1

        if (y2 - y1) < 10.0 or (x2 - x1) < 10.0:
            if clipped:
                self.stats.foreign_collapsed_drops += 1
            return None
        return x1, y1, x2, y2

    def update(self, detections: list[Detection], roi_bgr: np.ndarray, ts: float) -> list[OutputBox]:
        """Ingest one detection frame (e.g., at 5 FPS) and return active confirmed Chinese boxes."""
        self.stats.detect_steps += 1
        self._last_update_ts = ts
        roi_gray = cv2.cvtColor(roi_bgr, cv2.COLOR_BGR2GRAY)

        raw_zh = [d for d in detections if d.cls_id == CLS_ZH_SUB]
        raw_other = [d for d in detections if d.cls_id == CLS_OTHER_SUB]
        self.stats.raw_zh_dets += len(raw_zh)
        self.stats.raw_other_dets += len(raw_other)

        # 1. Update foreign subtitle protection boxes first
        self._update_foreign_boxes(raw_other)

        # 2. Filter candidate zh_sub detections
        valid_zh: list[Detection] = []
        for d in raw_zh:
            if d.conf < self.cfg.conf_min:
                continue
            if not self._is_geometrically_valid(d):
                self.stats.filtered_geom += 1
                continue
            if self._is_bilingual_foreign_band_conflict(d):
                self.stats.filtered_foreign_band += 1
                continue
            valid_zh.append(d)

        # 3. Greedy best-pair association between active tracks and detections
        pairs: list[tuple[float, int, int]] = []
        for ti, trk in enumerate(self._zh_tracks):
            for di, det in enumerate(valid_zh):
                sc = self._match_score(trk, det)
                if sc > 0.0:
                    pairs.append((sc, ti, di))
        pairs.sort(key=lambda x: x[0], reverse=True)

        matched_t: set[int] = set()
        matched_d: set[int] = set()
        for _, ti, di in pairs:
            if ti in matched_t or di in matched_d:
                continue
            matched_t.add(ti)
            matched_d.add(di)
            self._update_matched_track(self._zh_tracks[ti], valid_zh[di], roi_gray, ts)

        # 4. Handle unmatched existing tracks (smart pixel-diff coasting vs scene-cut drop)
        surviving: list[TrackBox] = []
        for ti, trk in enumerate(self._zh_tracks):
            if ti in matched_t:
                surviving.append(trk)
                continue

            if not trk.confirmed:
                # Tentative track vanished on next frame -> confirmed to be a 1-frame glitch!
                self.stats.filtered_tentative_glitches += 1
                continue

            trk.misses += 1
            trk.vx1 = 0.0
            trk.vx2 = 0.0
            if trk.misses > self.cfg.max_miss_steps:
                continue

            # Pixel-diff guard: hold only if pixels inside box are still similar to last detection
            cur_patch = _crop_patch_gray(roi_gray, self.y_offset, trk.x1, trk.y1, trk.x2, trk.y2)
            if cur_patch is not None and trk.last_patch is not None:
                mae = float(np.mean(np.abs(cur_patch.astype(np.float32) - trk.last_patch.astype(np.float32))))
                if mae >= self.cfg.pixel_mae_drop_thresh:
                    self.stats.scene_cut_drops += 1
                    continue

            self.stats.coasted_holds += 1
            surviving.append(trk)

        # 5. Spawn new tracks for unmatched detections (two-tier birth confirmation)
        for di, det in enumerate(valid_zh):
            if di in matched_d:
                continue
            in_band = self._is_in_zh_band(det)
            instant_confirm = (det.conf >= self.cfg.conf_instant and in_band)
            patch = _crop_patch_gray(roi_gray, self.y_offset, det.x1, det.y1, det.x2, det.y2)
            trk = TrackBox(
                track_id=self._next_id,
                x1=det.x1,
                y1=det.y1,
                x2=det.x2,
                y2=det.y2,
                conf=det.conf,
                last_ts=ts,
                hits=1,
                misses=0,
                confirmed=instant_confirm,
                last_patch=patch,
            )
            self._next_id += 1
            surviving.append(trk)

        self._zh_tracks = surviving

        # 6. Update running Chinese vertical band prior from high-confidence confirmed tracks
        for trk in self._zh_tracks:
            if trk.confirmed and trk.misses == 0 and trk.conf >= 0.65:
                if self._zh_band_y is None:
                    self._zh_band_y = trk.cy
                    self._zh_band_h = trk.h
                else:
                    self._zh_band_y = 0.94 * self._zh_band_y + 0.06 * trk.cy
                    self._zh_band_h = 0.94 * self._zh_band_h + 0.06 * trk.h
                self._zh_band_count += 1

        return self.get_boxes(ts, count_emitted=True)

    def get_boxes(self, ts: float, count_emitted: bool = False) -> list[OutputBox]:
        """Get rendered Chinese boxes at timestamp `ts` (supports smooth intermediate frames)."""
        c = self.cfg
        dt_sub = max(0.0, min(0.25, ts - self._last_update_ts))
        outputs: list[OutputBox] = []

        for trk in self._zh_tracks:
            if not trk.confirmed:
                continue

            # Compute bounded lookahead along active typewriter growth direction
            extra_right = 0.0
            extra_left = 0.0
            if trk.misses == 0:
                if trk.vx2 >= c.growth_vel_thresh:
                    extra_right = min(c.max_lookahead_px, trk.vx2 * (c.lookahead_sec + 0.5 * dt_sub))
                if trk.vx1 <= -c.growth_vel_thresh:
                    extra_left = min(c.max_lookahead_px, (-trk.vx1) * (c.lookahead_sec + 0.5 * dt_sub))

            x1 = max(0.0, trk.x1 - c.pad_x - extra_left)
            y1 = max(float(self.y_offset), trk.y1 - c.pad_y)
            x2 = min(float(self.frame_w), trk.x2 + c.pad_x + extra_right)
            y2 = min(float(self.frame_h), trk.y2 + c.pad_y)

            clipped = self._clip_against_foreign(x1, y1, x2, y2)
            if clipped is None:
                continue

            outputs.append(
                OutputBox(
                    track_id=trk.track_id,
                    x1=clipped[0],
                    y1=clipped[1],
                    x2=clipped[2],
                    y2=clipped[3],
                    conf=trk.conf,
                    coasted=(trk.misses > 0),
                )
            )

        if count_emitted:
            self.stats.emitted_zh_boxes += len(outputs)
        return outputs
