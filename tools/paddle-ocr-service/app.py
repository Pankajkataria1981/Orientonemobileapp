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
"""
from __future__ import annotations

import io
import re
from typing import Optional

from fastapi import FastAPI, UploadFile, File, Form
from fastapi.responses import JSONResponse
from PIL import Image
import numpy as np
from paddleocr import PaddleOCR

app = FastAPI(title="OrientOne PaddleOCR tier")

# One engine, loaded once. English model covers Latin letters + digits used on Indian plates, odometers and bills.
# use_angle_cls fixes 90/180-rotated crops (plates photographed sideways). show_log quiet so logs stay small.
_ocr = PaddleOCR(use_angle_cls=True, lang="en", show_log=False)

# ---------------------------------------------------------------- recognition

class Line:
    __slots__ = ("text", "conf", "top", "left")

    def __init__(self, text: str, conf: float, top: float, left: float):
        self.text, self.conf, self.top, self.left = text, conf, top, left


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


# ---------------------------------------------------------------- parsing per kind

_PLATE_SHAPE = re.compile(r"^([A-Z]{2})(\d{1,2})([A-Z]{0,3})(\d{1,4})$")


def _norm_plate(s: str) -> str:
    return re.sub(r"[^A-Z0-9]", "", s.upper())


def _parse_plate(lines: list[Line]) -> dict:
    # Candidate strings: each line alone, each adjacent pair joined (stacked plate), and the whole set joined.
    texts: list[tuple[str, float]] = []
    for i, l in enumerate(lines):
        texts.append((l.text, l.conf))
        if i + 1 < len(lines):
            texts.append((l.text + " " + lines[i + 1].text, min(l.conf, lines[i + 1].conf)))
    if len(lines) > 2:
        texts.append((" ".join(l.text for l in lines), min(l.conf for l in lines)))

    best: Optional[str] = None
    best_conf = 0.0
    for raw, conf in texts:
        norm = _norm_plate(raw.replace("IND", ""))
        if not (6 <= len(norm) <= 11):
            continue
        if _PLATE_SHAPE.match(norm):
            # Prefer a longer valid plate (a full stacked read beats a short bottom-line fragment).
            if best is None or len(norm) > len(best) or (len(norm) == len(best) and conf > best_conf):
                best, best_conf = norm, conf
    if best is None:
        return {"vehicle_number": None, "confidence": 0.0}
    return {"vehicle_number": best, "confidence": round(best_conf, 3)}


def _parse_odometer(lines: list[Line]) -> dict:
    best: Optional[str] = None
    best_conf = 0.0
    for l in lines:
        up = l.text.upper()
        if "TRIP" in up:  # trip meter is not the total odometer
            continue
        for m in re.finditer(r"\d[\d,\. ]{1,8}\d|\d", l.text):
            digits = re.sub(r"[^\d]", "", m.group())  # a space/comma is digit grouping, not a decimal
            if 3 <= len(digits) <= 7 and (best is None or len(digits) > len(best)):
                best, best_conf = digits, l.conf
    if best is None:
        return {"odometer_km": None, "confidence": 0.0}
    return {"odometer_km": int(best), "confidence": round(best_conf, 3)}


def _decimals(text: str) -> list[float]:
    out = []
    for m in re.finditer(r"\d{1,6}(?:[\.,]\d{1,3})?", text):
        try:
            out.append(float(m.group().replace(",", ".")))
        except ValueError:
            pass
    return out


def _parse_pump(lines: list[Line]) -> dict:
    rate = qty = amount = None
    conf = max((l.conf for l in lines), default=0.0)
    values = [(v, l.conf) for l in lines for v in _decimals(l.text)]
    nums = [v for v, _ in values]
    if nums:
        # Rate: a realistic Indian fuel price per unit. Amount: the largest money value. Quantity: a mid value < 200.
        rate = next((v for v in sorted(nums) if 40 <= v <= 320), None)
        amount = max(nums) if max(nums) >= 10 else None
        qty = next((v for v in sorted(nums) if v < 200 and v not in (rate, amount)), None)
    return {"rate": rate, "quantity": qty, "amount": amount,
            "photo_of_a_screen_or_printout": None, "confidence": round(conf, 3)}


_BILL = re.compile(r"(?:BILL|INVOICE|INV|RECEIPT|RCPT|TXN|TRANS(?:ACTION)?|MEMO)\s*(?:NO|NUMBER|#|ID)?\s*[:\.\-#]?\s*([A-Z0-9][A-Z0-9\-/]{2,20})", re.I)
_DATE = re.compile(r"\b(\d{1,2})[\-/\.](\d{1,2})[\-/\.](\d{2,4})\b|\b(\d{4})[\-/\.](\d{1,2})[\-/\.](\d{1,2})\b")
_STATION_WORDS = ("FILLING STATION", "SERVICE STATION", "PETROL PUMP", "INDIAN OIL", "INDIANOIL", "IOCL", "BPCL",
                  "BHARAT PETROLEUM", "HPCL", "HINDUSTAN PETROLEUM", "NAYARA", "JIO-BP", "JIOBP", "RELIANCE",
                  "ESSAR", "SHELL", "IGL", "MGL")
_FIELD_LABEL = re.compile(r"^\s*(BILL|TRN|TXN|ATND|RECEIPT|VEHI|MOB|DATE|TIME|FP|NOZ|NOZL|FUEL|PRESET|RATE|SALE|VOL|AMOUNT|AMT|QTY|QUANT|NET|TOTAL|GST|TIN|PRICE)\b", re.I)


def _to_iso(m: re.Match) -> Optional[str]:
    try:
        if m.group(1):
            d, mth, y = int(m.group(1)), int(m.group(2)), int(m.group(3))
            if y < 100:
                y += 2000
        else:
            y, mth, d = int(m.group(4)), int(m.group(5)), int(m.group(6))
        if 1 <= mth <= 12 and 1 <= d <= 31:
            return f"{y:04d}-{mth:02d}-{d:02d}"
    except (ValueError, TypeError):
        pass
    return None


def _parse_receipt(lines: list[Line]) -> dict:
    bill = date = station = None
    amount = None
    conf = max((l.conf for l in lines), default=0.0)
    for l in lines:
        up = l.text.upper()
        if bill is None:
            bm = _BILL.search(up)
            if bm and any(c.isdigit() for c in bm.group(1)):
                bill = bm.group(1).strip()
        if date is None:
            dm = _DATE.search(up)
            if dm:
                date = _to_iso(dm)
        if station is None and any(w in up for w in _STATION_WORDS):
            station = l.text.strip()
        if re.search(r"TOTAL|AMOUNT|AMT|NET|PAYABLE|RS|INR|SALE", up):
            for v in _decimals(l.text):
                if (amount is None or v > amount) and v < 1_000_000:
                    amount = v
    if station is None:
        station = next((l.text.strip() for l in lines
                        if len(l.text.strip()) >= 4 and any(c.isalpha() for c in l.text) and not _FIELD_LABEL.match(l.text.strip())), None)
    return {"bill_number": bill, "bill_date": date, "station_name": station,
            "vehicle_number": None, "rate": None, "quantity": None, "amount": amount, "confidence": round(conf, 3)}


_PARSERS = {
    "NUMBERPLATE": _parse_plate,
    "ODOMETER": _parse_odometer,
    "PUMPDISPLAY": _parse_pump,
    "RECEIPT": _parse_receipt,
}


@app.get("/health")
def health():
    return {"status": "ok", "engine": "paddleocr"}


@app.post("/ocr")
async def ocr(file: UploadFile = File(...), kind: str = Form(...)):
    key = re.sub(r"[^A-Z]", "", kind.upper())
    parser = _PARSERS.get(key)
    if parser is None:
        # SelfieCheck (face counting) and anything else are not text OCR — let the caller fall through to Ollama.
        return JSONResponse(status_code=422, content={"error": f"unsupported kind: {kind}"})
    data = await file.read()
    try:
        lines = _recognise(data)
    except Exception as ex:  # a decode / engine error must not 500 the caller into a hard failure; report it.
        return JSONResponse(status_code=500, content={"error": f"ocr failed: {ex}"})
    return parser(lines)
