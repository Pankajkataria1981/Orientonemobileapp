"""
Parsing of recognised OCR lines into the structured JSON the OrientOne server expects. Kept free of any PaddleOCR /
heavy imports so it can be unit-tested on its own (see test_parsing.py). app.py runs PaddleOCR, builds the Line list,
and dispatches here via PARSERS.
"""
from __future__ import annotations

import re
from typing import Optional


class Line:
    """A recognised text line: text, confidence (0..1), and the top/left of its bounding box in the image."""
    __slots__ = ("text", "conf", "top", "left")

    def __init__(self, text: str, conf: float, top: float = 0.0, left: float = 0.0):
        self.text, self.conf, self.top, self.left = text, conf, top, left


# ---------------------------------------------------------------- number plate

_PLATE_SHAPE = re.compile(r"^([A-Z]{2})(\d{1,2})([A-Z]{0,3})(\d{1,4})$")


def _norm_plate(s: str) -> str:
    return re.sub(r"[^A-Z0-9]", "", s.upper())


def parse_plate(lines: list[Line]) -> dict:
    # Normalised plate fragments (drop the "IND" country row; keep anything that could be part of a plate).
    frags: list[tuple[str, float]] = []
    for l in lines:
        norm = _norm_plate(l.text.replace("IND", ""))
        if 1 <= len(norm) <= 10:
            frags.append((norm, l.conf))

    # Candidates: each fragment alone; and joins of the SUBSTANTIAL fragments only (>=3 chars — a real plate row, not a
    # stray "70"/"3M"/"C" from the background). Every ordered pair of substantial fragments is tried, so a two-line
    # plate joins even when noise sits between the rows in reading order or the photo is rotated; the whole substantial
    # set joined in reading order is tried too. Only the correct pairing forms a valid plate, so wrong joins fall out on
    # shape — and requiring >=3 chars stops a short junk fragment from fabricating a plausible-but-wrong plate.
    n = len(frags)
    joinable = [f for f in frags if len(f[0]) >= 3]
    cands: list[tuple[str, float]] = list(frags)
    for i in range(len(joinable)):
        for j in range(len(joinable)):
            if i != j:
                cands.append((joinable[i][0] + joinable[j][0], min(joinable[i][1], joinable[j][1])))
    if len(joinable) > 1:
        cands.append(("".join(f[0] for f in joinable), min(f[1] for f in joinable)))

    best: Optional[str] = None
    best_conf = 0.0
    for norm, conf in cands:
        if not (6 <= len(norm) <= 11):
            continue
        if _PLATE_SHAPE.match(norm):
            # Prefer a longer valid plate (a full stacked read beats a short bottom-line fragment).
            if best is None or len(norm) > len(best) or (len(norm) == len(best) and conf > best_conf):
                best, best_conf = norm, conf
    if best is None:
        return {"vehicle_number": None, "confidence": 0.0}

    # Honest confidence: an Indian plate is normally 9-10 chars. A short result (<8) while more than one fragment was
    # recognised is very likely a PARTIAL read (a row was missed or couldn't be joined) — return low confidence so the
    # server escalates to the deep Ollama model instead of saving a confident-but-wrong fragment.
    conf = best_conf
    if len(best) < 8 and n >= 2:
        conf = min(conf, 0.35)
    return {"vehicle_number": best, "confidence": round(conf, 3)}


# ---------------------------------------------------------------- odometer

_ODO_CONFUSE = {"O": "0", "D": "0", "I": "1", "L": "1", "S": "5", "B": "8", "Z": "2"}
_ODO_TENTHS = re.compile(r"^(.*\d)\.(\d)$")


def _odo_fix_confusions(text: str) -> str:
    # Fix O/0, I/1 etc. ONLY next to a digit, so a rotated/blurry reading like "I8I5O.7" becomes "18150.7" while
    # words such as "ODO" or "KM" are left intact. Mirrors OdometerParser.Parse on the C# (device) side.
    out = []
    for i, ch in enumerate(text):
        prev = text[i - 1] if i > 0 else ""
        nxt = text[i + 1] if i + 1 < len(text) else ""
        if ch in _ODO_CONFUSE and (prev.isdigit() or nxt.isdigit()):
            out.append(_ODO_CONFUSE[ch])
        else:
            out.append(ch)
    return "".join(out)


def parse_odometer(lines: list[Line]) -> dict:
    best: Optional[str] = None
    best_conf = 0.0
    for l in lines:
        up = l.text.upper()
        if "TRIP" in up:  # trip meter is not the total odometer
            continue
        text = _odo_fix_confusions(up)
        for m in re.finditer(r"\d[\d,\. ]{1,8}\d|\d", text):
            raw = m.group()
            # Only a DECIMAL POINT marks the tenths wheel (e.g. a bike's "18150.7" is 18150 km); drop it. A space or
            # comma is OCR digit grouping ("14672 7" is 146727), so those are kept as part of the number.
            tenths = _ODO_TENTHS.match(raw)
            if tenths:
                raw = tenths.group(1)
            digits = re.sub(r"[^\d]", "", raw)
            if 3 <= len(digits) <= 7 and (best is None or len(digits) > len(best)):
                best, best_conf = digits, l.conf
    if best is None:
        return {"odometer_km": None, "confidence": 0.0}
    return {"odometer_km": int(best), "confidence": round(best_conf, 3)}


# ---------------------------------------------------------------- pump display

def _decimals(text: str) -> list[float]:
    out = []
    for m in re.finditer(r"\d{1,6}(?:[\.,]\d{1,3})?", text):
        try:
            out.append(float(m.group().replace(",", ".")))
        except ValueError:
            pass
    return out


def parse_pump(lines: list[Line]) -> dict:
    rate = qty = amount = None
    conf = max((l.conf for l in lines), default=0.0)
    nums = [v for l in lines for v in _decimals(l.text)]
    if nums:
        # Rate: a realistic Indian fuel price per unit. Amount: the largest money value. Quantity: a mid value < 200.
        rate = next((v for v in sorted(nums) if 40 <= v <= 320), None)
        amount = max(nums) if max(nums) >= 10 else None
        qty = next((v for v in sorted(nums) if v < 200 and v not in (rate, amount)), None)
    return {"rate": rate, "quantity": qty, "amount": amount,
            "photo_of_a_screen_or_printout": None, "confidence": round(conf, 3)}


# ---------------------------------------------------------------- receipt

_BILL = re.compile(r"(?:BILL|INVOICE|INV|RECEIPT|RCPT|TXN|TRANS(?:ACTION)?|MEMO)\s*(?:NO|NUMBER|#|ID)?\s*[:\.\-#]?\s*([A-Z0-9][A-Z0-9\-/]{2,20})", re.I)
_DATE = re.compile(r"\b(\d{1,2})[\-/\.](\d{1,2})[\-/\.](\d{2,4})\b|\b(\d{4})[\-/\.](\d{1,2})[\-/\.](\d{1,2})\b")
_STATION_WORDS = ("FILLING STATION", "SERVICE STATION", "PETROL PUMP", "INDIAN OIL", "INDIANOIL", "IOCL", "BPCL",
                  "BHARAT PETROLEUM", "HPCL", "HINDUSTAN PETROLEUM", "NAYARA", "JIO-BP", "JIOBP", "RELIANCE",
                  "ESSAR", "SHELL", "IGL", "MGL")
_FIELD_LABEL = re.compile(r"^\s*(BILL|TRN|TXN|ATND|RECEIPT|VEHI|MOB|DATE|TIME|FP|NOZ|NOZL|FUEL|PRESET|RATE|SALE|VOL|AMOUNT|AMT|QTY|QUANT|NET|TOTAL|GST|TIN|PRICE)\b", re.I)


def _to_iso(m: "re.Match") -> Optional[str]:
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


def parse_receipt(lines: list[Line]) -> dict:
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


PARSERS = {
    "NUMBERPLATE": parse_plate,
    "ODOMETER": parse_odometer,
    "PUMPDISPLAY": parse_pump,
    "RECEIPT": parse_receipt,
}
