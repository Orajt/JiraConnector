"""Lightweight, 100% offline local OCR & bounding-box redaction service.

All image processing runs strictly in RAM (io.BytesIO); no raw or redacted
images are ever written to disk.
"""

from __future__ import annotations

import io
import json
import math
import re
from typing import Any

import pytesseract
from fastapi import FastAPI, File, Form, HTTPException, UploadFile
from fastapi.responses import Response
from PIL import Image, ImageDraw, ImageOps, ImageStat
from pytesseract import Output

UPSCALE_FACTOR = 2.0
TESSERACT_LANG = "pol+eng"
TESSERACT_CONFIG = "--psm 6"

_OCR_EMAIL_AT_RE = re.compile(
    r"^([<(\[\"']*[A-Za-z0-9._%+-]+)[©®]([A-Za-z0-9.-]+\.[A-Za-z]{2,}[>)\"'\],;:!?]*)$"
)
_EMAIL_TOKEN_RE = re.compile(
    r"^[<(\[\"']*[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}[>)\"'\],;:!?]*$"
)


def _overlap_ratio_of_smaller(a: dict[str, Any], b: dict[str, Any]) -> float:
    ax1, ay1 = a["x"], a["y"]
    ax2, ay2 = ax1 + a["width"], ay1 + a["height"]
    bx1, by1 = b["x"], b["y"]
    bx2, by2 = bx1 + b["width"], by1 + b["height"]

    ix1, iy1 = max(ax1, bx1), max(ay1, by1)
    ix2, iy2 = min(ax2, bx2), min(ay2, by2)
    inter = max(0, ix2 - ix1) * max(0, iy2 - iy1)
    if inter == 0:
        return 0.0

    area_a = max(1, a["width"] * a["height"])
    area_b = max(1, b["width"] * b["height"])
    return inter / min(area_a, area_b)

app = FastAPI(title="Local OCR Redaction Service", version="1.0.0")


@app.get("/health")
def health() -> dict[str, str]:
    return {"status": "ok"}


@app.post("/ocr-extract")
async def ocr_extract(image: UploadFile = File(...)) -> dict[str, Any]:
    raw_bytes = await image.read()
    if not raw_bytes:
        raise HTTPException(status_code=400, detail="Empty image payload.")

    try:
        with Image.open(io.BytesIO(raw_bytes)) as src_img:
            image_width, image_height = src_img.size
            gray = src_img.convert("L")
            if ImageStat.Stat(gray).mean[0] < 128.0:
                gray = ImageOps.invert(gray)
    except Exception as exc:
        raise HTTPException(status_code=400, detail=f"Invalid image: {exc}") from exc

    upscaled_size = (
        max(1, int(round(image_width * UPSCALE_FACTOR))),
        max(1, int(round(image_height * UPSCALE_FACTOR))),
    )
    upscaled = gray.resize(upscaled_size, Image.Resampling.LANCZOS)

    data = pytesseract.image_to_data(
        upscaled,
        lang=TESSERACT_LANG,
        config=TESSERACT_CONFIG,
        output_type=Output.DICT,
    )

    lines: dict[tuple[int, int, int], list[dict[str, Any]]] = {}
    n_items = len(data.get("text", []))

    for i in range(n_items):
        token = (data["text"][i] or "").strip()
        if not token:
            continue
        token = _OCR_EMAIL_AT_RE.sub(r"\1@\2", token)

        try:
            conf = float(data["conf"][i])
        except (ValueError, TypeError):
            conf = -1.0

        if conf < 0:
            continue

        left = float(data["left"][i])
        top = float(data["top"][i])
        width = float(data["width"][i])
        height = float(data["height"][i])

        # Scale back from upscaled coordinates to original image dimensions,
        # rounding outward and clamping to [0, image_width] x [0, image_height].
        x1 = max(0, min(image_width, math.floor(left / UPSCALE_FACTOR)))
        y1 = max(0, min(image_height, math.floor(top / UPSCALE_FACTOR)))
        x2 = max(x1, min(image_width, math.ceil((left + width) / UPSCALE_FACTOR)))
        y2 = max(y1, min(image_height, math.ceil((top + height) / UPSCALE_FACTOR)))

        line_key = (
            int(data["block_num"][i]),
            int(data["par_num"][i]),
            int(data["line_num"][i]),
        )
        lines.setdefault(line_key, []).append(
            {
                "text": token,
                "x": x1,
                "y": y1,
                "width": x2 - x1,
                "height": y2 - y1,
                "confidence": round(conf, 2),
            }
        )

    # Pass 2: lang="eng" fallback exclusively for email tokens containing '@'
    # (fixes monospace '@' misread by pol+eng, e.g. as 'QG').
    eng_data = pytesseract.image_to_data(
        upscaled,
        lang="eng",
        config=TESSERACT_CONFIG,
        output_type=Output.DICT,
    )
    eng_n = len(eng_data.get("text", []))
    extra_line_idx = (max((k[0] for k in lines.keys()), default=0)) + 1

    for i in range(eng_n):
        token = (eng_data["text"][i] or "").strip()
        if not token or "@" not in token:
            continue
        if not _EMAIL_TOKEN_RE.match(token):
            continue

        try:
            conf = float(eng_data["conf"][i])
        except (ValueError, TypeError):
            conf = -1.0
        if conf < 0:
            continue

        left = float(eng_data["left"][i])
        top = float(eng_data["top"][i])
        width = float(eng_data["width"][i])
        height = float(eng_data["height"][i])

        x1 = max(0, min(image_width, math.floor(left / UPSCALE_FACTOR)))
        y1 = max(0, min(image_height, math.floor(top / UPSCALE_FACTOR)))
        x2 = max(x1, min(image_width, math.ceil((left + width) / UPSCALE_FACTOR)))
        y2 = max(y1, min(image_height, math.ceil((top + height) / UPSCALE_FACTOR)))

        eng_word = {
            "text": token,
            "x": x1,
            "y": y1,
            "width": x2 - x1,
            "height": y2 - y1,
            "confidence": round(conf, 2),
        }

        best_match: dict[str, Any] | None = None
        best_ratio = 0.0
        for line_words in lines.values():
            for existing in line_words:
                if "@" in existing["text"]:
                    continue
                ratio = _overlap_ratio_of_smaller(eng_word, existing)
                if ratio >= 0.5 and ratio > best_ratio:
                    best_ratio = ratio
                    best_match = existing

        if best_match is not None:
            best_match["text"] = eng_word["text"]
            best_match["confidence"] = max(best_match["confidence"], eng_word["confidence"])
        else:
            lines.setdefault((extra_line_idx, 0, 0), []).append(eng_word)
            extra_line_idx += 1

    text_parts: list[str] = []
    words_out: list[dict[str, Any]] = []
    cursor = 0

    for line_idx, line_key in enumerate(sorted(lines.keys())):
        if line_idx > 0:
            text_parts.append("\n")
            cursor += 1

        for word_idx, w in enumerate(lines[line_key]):
            if word_idx > 0:
                text_parts.append(" ")
                cursor += 1

            word_text = w["text"]
            start = cursor
            end = start + len(word_text)
            text_parts.append(word_text)
            cursor = end

            words_out.append(
                {
                    "text": word_text,
                    "start": start,
                    "end": end,
                    "x": w["x"],
                    "y": w["y"],
                    "width": w["width"],
                    "height": w["height"],
                    "confidence": w["confidence"],
                }
            )

    return {
        "text": "".join(text_parts),
        "words": words_out,
        "image_width": image_width,
        "image_height": image_height,
    }


@app.post("/apply-boxes")
async def apply_boxes(
    image: UploadFile = File(...),
    boxes: str = Form("[]"),
    padding: int = Form(3),
) -> Response:
    raw_bytes = await image.read()
    if not raw_bytes:
        raise HTTPException(status_code=400, detail="Empty image payload.")

    try:
        parsed_boxes = json.loads(boxes) if boxes.strip() else []
        if not isinstance(parsed_boxes, list):
            raise ValueError("boxes must be a JSON array.")
    except Exception as exc:
        raise HTTPException(status_code=400, detail=f"Invalid boxes JSON: {exc}") from exc

    pad = max(0, int(padding))

    try:
        with Image.open(io.BytesIO(raw_bytes)) as src_img:
            if src_img.mode in ("RGBA", "LA") or (
                src_img.mode == "P" and "transparency" in src_img.info
            ):
                img = src_img.convert("RGBA")
                fill_color: tuple[int, ...] = (0, 0, 0, 255)
            else:
                img = src_img.convert("RGB")
                fill_color = (0, 0, 0)
    except Exception as exc:
        raise HTTPException(status_code=400, detail=f"Invalid image: {exc}") from exc

    image_width, image_height = img.size

    if parsed_boxes:
        draw = ImageDraw.Draw(img)
        for box in parsed_boxes:
            if not isinstance(box, dict):
                continue
            bx = int(box.get("x", 0))
            by = int(box.get("y", 0))
            bw = int(box.get("width", 0))
            bh = int(box.get("height", 0))
            if bw <= 0 or bh <= 0:
                continue

            x1 = max(0, min(image_width, bx - pad))
            y1 = max(0, min(image_height, by - pad))
            x2 = max(0, min(image_width, bx + bw + pad))
            y2 = max(0, min(image_height, by + bh + pad))
            if x2 > x1 and y2 > y1:
                draw.rectangle([x1, y1, x2, y2], fill=fill_color)

    out_buf = io.BytesIO()
    img.save(out_buf, format="PNG")
    return Response(content=out_buf.getvalue(), media_type="image/png")
