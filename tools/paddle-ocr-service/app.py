"""
OrientOne fast on-network OCR tier (PaddleOCR).

A tiny HTTP service that reads fuel-wizard photos (number plate, odometer, pump display, receipt) with PaddleOCR and
returns the SAME JSON shape the server's Ollama vision client already parses. It is the FAST middle tier: the phone's
on-device ML Kit is tier 1, this service is tier 2 (sub-second to a couple of seconds on CPU), and the heavy Ollama
vision model stays as tier 3 for the hard reads this service is unsure about.

Privacy: this runs on the office network (same box as Ollama). Evidence images are read transiently for OCR and are
NEVER written to disk and NEVER sent anywhere else. Bind it to the LAN / Tailscale address only (see README.md).

Run:  uvicorn app:app --host 0.0.0.0 --port 8099
Health: GET /health  ->  {"status":"ok","engine":"paddleocr"}
Read:   POST /ocr   multipart: file=<jpeg>, kind=NumberPlate|Odometer|PumpDisplay|Receipt

The line → structured-JSON parsing lives in parsing.py (import-light, unit-tested in test_parsing.py).
"""
from __future__ import annotations

import io
import re

from fastapi import FastAPI, UploadFile, File, Form
from fastapi.responses import JSONResponse
from PIL import Image
import numpy as np
from paddleocr import PaddleOCR

from parsing import Line, PARSERS

app = FastAPI(title="OrientOne PaddleOCR tier")

# One engine, loaded once. English model covers Latin letters + digits used on Indian plates, odometers and bills.
# use_angle_cls fixes 90/180-rotated crops (plates photographed sideways). show_log quiet so logs stay small.
_ocr = PaddleOCR(use_angle_cls=True, lang="en", show_log=False)


def _recognise(image_bytes: bytes) -> list[Line]:
    """Run PaddleOCR and return text lines with confidence and position (top,left of the box)."""
    img = Image.open(io.BytesIO(image_bytes)).convert("RGB")
    arr = np.asarray(img)
    raw = _ocr.ocr(arr, cls=True)
    lines: list[Line] = []
    # Classic PaddleOCR returns [[ [box, (text, conf)], ... ]]; guard for the empty / None page.
    for page in raw or []:
        for entry in page or []:
            try:
                box, (text, conf) = entry[0], entry[1]
            except (ValueError, TypeError, IndexError):
                continue
            if not text:
                continue
            ys = [p[1] for p in box]
            xs = [p[0] for p in box]
            lines.append(Line(str(text), float(conf), min(ys), min(xs)))
    # Reading order: top-to-bottom, then left-to-right (handles two-line/stacked plates).
    lines.sort(key=lambda l: (round(l.top / 12.0), l.left))
    return lines


@app.get("/health")
def health():
    return {"status": "ok", "engine": "paddleocr"}


@app.post("/ocr")
async def ocr(file: UploadFile = File(...), kind: str = Form(...)):
    key = re.sub(r"[^A-Z]", "", kind.upper())
    parser = PARSERS.get(key)
    if parser is None:
        # SelfieCheck (face counting) and anything else are not text OCR — let the caller fall through to Ollama.
        return JSONResponse(status_code=422, content={"error": f"unsupported kind: {kind}"})
    data = await file.read()
    try:
        lines = _recognise(data)
    except Exception as ex:  # a decode / engine error must not 500 the caller into a hard failure; report it.
        return JSONResponse(status_code=500, content={"error": f"ocr failed: {ex}"})
    return parser(lines)
