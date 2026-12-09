"""Bottom-35% subtitle detector supporting ONNX Runtime and Ultralytics PyTorch backends."""

from __future__ import annotations

from dataclasses import dataclass
from pathlib import Path

import cv2
import numpy as np

CLS_ZH_SUB = 0
CLS_OTHER_SUB = 1


@dataclass(slots=True)
class Detection:
    """Single detected subtitle box in full-frame pixel coordinates."""

    x1: float
    y1: float
    x2: float
    y2: float
    conf: float
    cls_id: int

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


def _letterbox(
    img: np.ndarray,
    new_shape: tuple[int, int] = (256, 960),
    color: tuple[int, int, int] = (114, 114, 114),
) -> tuple[np.ndarray, float, tuple[float, float]]:
    """Resize and pad image to `new_shape` (height, width) preserving aspect ratio."""
    h, w = img.shape[:2]
    target_h, target_w = new_shape
    ratio = min(target_h / h, target_w / w)
    nw, nh = int(round(w * ratio)), int(round(h * ratio))
    dw = (target_w - nw) / 2.0
    dh = (target_h - nh) / 2.0

    if (w, h) != (nw, nh):
        img = cv2.resize(img, (nw, nh), interpolation=cv2.INTER_LINEAR)

    top, bottom = int(round(dh - 0.1)), int(round(dh + 0.1))
    left, right = int(round(dw - 0.1)), int(round(dw + 0.1))
    padded = cv2.copyMakeBorder(img, top, bottom, left, right, cv2.BORDER_CONSTANT, value=color)
    return padded, ratio, (left, top)


def _agnostic_nms(boxes: np.ndarray, scores: np.ndarray, iou_thresh: float) -> list[int]:
    """Class-agnostic Greedy NMS so duplicate zh_sub/other_sub boxes on the same line resolve cleanly."""
    if len(boxes) == 0:
        return []
    x1, y1, x2, y2 = boxes[:, 0], boxes[:, 1], boxes[:, 2], boxes[:, 3]
    areas = np.maximum(0.0, x2 - x1) * np.maximum(0.0, y2 - y1)
    order = scores.argsort()[::-1]
    keep: list[int] = []

    while order.size > 0:
        i = int(order[0])
        keep.append(i)
        if order.size == 1:
            break
        rest = order[1:]
        xx1 = np.maximum(x1[i], x1[rest])
        yy1 = np.maximum(y1[i], y1[rest])
        xx2 = np.minimum(x2[i], x2[rest])
        yy2 = np.minimum(y2[i], y2[rest])
        inter = np.maximum(0.0, xx2 - xx1) * np.maximum(0.0, yy2 - yy1)
        iou = inter / (areas[i] + areas[rest] - inter + 1e-6)
        order = rest[iou <= iou_thresh]
    return keep


class SubtitleDetector:
    """Detect `zh_sub` (0) and `other_sub` (1) inside the bottom-35% ROI of a video frame."""

    def __init__(
        self,
        weights: str | Path,
        device: str = "0",
        roi_bottom_ratio: float = 0.35,
        conf_thresh: float = 0.25,
        iou_thresh: float = 0.45,
        imgsz: tuple[int, int] = (256, 960),
    ) -> None:
        self.weights = Path(weights)
        if not self.weights.exists():
            raise FileNotFoundError(f"Model weights not found: {self.weights}")

        self.device = str(device)
        self.roi_bottom_ratio = float(roi_bottom_ratio)
        self.conf_thresh = float(conf_thresh)
        self.iou_thresh = float(iou_thresh)
        self.imgsz = imgsz
        self.backend = "onnx" if self.weights.suffix.lower() == ".onnx" else "pt"

        if self.backend == "onnx":
            import onnxruntime as ort

            avail = ort.get_available_providers()
            providers: list[str | tuple[str, dict]] = []
            if self.device != "cpu" and "CUDAExecutionProvider" in avail:
                dev_id = int(self.device.split(",")[0]) if self.device.isdigit() else 0
                providers.append(("CUDAExecutionProvider", {"device_id": dev_id}))
            providers.append("CPUExecutionProvider")
            self._sess = ort.InferenceSession(str(self.weights), providers=providers)
            inp = self._sess.get_inputs()[0]
            self._inp_name = inp.name
            if len(inp.shape) == 4 and isinstance(inp.shape[2], int) and isinstance(inp.shape[3], int):
                self.imgsz = (int(inp.shape[2]), int(inp.shape[3]))
        else:
            from ultralytics import YOLO

            self._model = YOLO(str(self.weights))

    def crop_roi(self, frame_bgr: np.ndarray) -> tuple[np.ndarray, int]:
        """Extract the bottom-35% region and return `(roi_bgr, y_offset)`."""
        h = frame_bgr.shape[0]
        y_offset = int(round(h * (1.0 - self.roi_bottom_ratio)))
        return frame_bgr[y_offset:, :], y_offset

    def detect_roi(self, roi_bgr: np.ndarray, y_offset: int, full_w: int, full_h: int) -> list[Detection]:
        """Run detection on an already-cropped bottom ROI and map boxes to full-frame coordinates."""
        if self.backend == "onnx":
            return self._detect_onnx(roi_bgr, y_offset, full_w, full_h)
        return self._detect_pt(roi_bgr, y_offset, full_w, full_h)

    def detect(self, frame_bgr: np.ndarray) -> tuple[list[Detection], np.ndarray, int]:
        """Crop bottom ROI, run inference, and return `(detections, roi_bgr, y_offset)`."""
        full_h, full_w = frame_bgr.shape[:2]
        roi_bgr, y_offset = self.crop_roi(frame_bgr)
        dets = self.detect_roi(roi_bgr, y_offset, full_w, full_h)
        return dets, roi_bgr, y_offset

    def _detect_onnx(
        self, roi_bgr: np.ndarray, y_offset: int, full_w: int, full_h: int
    ) -> list[Detection]:
        padded, ratio, (pad_x, pad_y) = _letterbox(roi_bgr, self.imgsz)
        rgb = cv2.cvtColor(padded, cv2.COLOR_BGR2RGB)
        blob = np.ascontiguousarray(rgb.transpose(2, 0, 1), dtype=np.float32) * (1.0 / 255.0)
        blob = blob[None, ...]

        raw = self._sess.run(None, {self._inp_name: blob})[0]  # (1, 4+nc, N)
        preds = raw[0].T  # (N, 4+nc)
        xywh = preds[:, :4]
        cls_scores = preds[:, 4:]
        cls_ids = np.argmax(cls_scores, axis=1)
        confs = cls_scores[np.arange(len(preds)), cls_ids]

        mask = confs >= self.conf_thresh
        if not np.any(mask):
            return []

        xywh = xywh[mask]
        confs = confs[mask]
        cls_ids = cls_ids[mask]

        boxes = np.empty_like(xywh)
        boxes[:, 0] = (xywh[:, 0] - xywh[:, 2] * 0.5 - pad_x) / ratio
        boxes[:, 1] = (xywh[:, 1] - xywh[:, 3] * 0.5 - pad_y) / ratio + y_offset
        boxes[:, 2] = (xywh[:, 0] + xywh[:, 2] * 0.5 - pad_x) / ratio
        boxes[:, 3] = (xywh[:, 1] + xywh[:, 3] * 0.5 - pad_y) / ratio + y_offset

        boxes[:, [0, 2]] = np.clip(boxes[:, [0, 2]], 0.0, float(full_w))
        boxes[:, [1, 3]] = np.clip(boxes[:, [1, 3]], float(y_offset), float(full_h))

        keep = _agnostic_nms(boxes, confs, self.iou_thresh)
        return [
            Detection(
                x1=float(boxes[i, 0]),
                y1=float(boxes[i, 1]),
                x2=float(boxes[i, 2]),
                y2=float(boxes[i, 3]),
                conf=float(confs[i]),
                cls_id=int(cls_ids[i]),
            )
            for i in keep
        ]

    def _detect_pt(
        self, roi_bgr: np.ndarray, y_offset: int, full_w: int, full_h: int
    ) -> list[Detection]:
        res = self._model.predict(
            roi_bgr,
            imgsz=list(self.imgsz),
            conf=self.conf_thresh,
            iou=self.iou_thresh,
            agnostic_nms=True,
            device=self.device,
            verbose=False,
        )[0]
        if res.boxes is None or len(res.boxes) == 0:
            return []

        xyxy = res.boxes.xyxy.cpu().numpy()
        confs = res.boxes.conf.cpu().numpy()
        clss = res.boxes.cls.cpu().numpy().astype(int)

        dets: list[Detection] = []
        for box, cf, cid in zip(xyxy, confs, clss):
            x1 = float(np.clip(box[0], 0.0, full_w))
            y1 = float(np.clip(box[1] + y_offset, y_offset, full_h))
            x2 = float(np.clip(box[2], 0.0, full_w))
            y2 = float(np.clip(box[3] + y_offset, y_offset, full_h))
            dets.append(Detection(x1=x1, y1=y1, x2=x2, y2=y2, conf=float(cf), cls_id=int(cid)))
        return dets
