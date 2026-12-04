"""
Local tests for parsing.py (no PaddleOCR needed):  python test_parsing.py
Cases mirror the real reads seen on the VM, so a regression in the plate joiner/confidence logic is caught here.
"""
from parsing import Line, parse_plate, parse_odometer, parse_receipt


def L(text, conf=0.95, top=0.0, left=0.0):
    return Line(text, conf, top, left)


def check(name, cond):
    print(("PASS" if cond else "FAIL") + "  " + name)
    if not cond:
        raise SystemExit("FAILED: " + name)


# 1. Two-line plate with BACKGROUND text sitting between the rows (the AF2607 case): the full plate must still be
#    joined even though "3M"/"A94495" break the reading-order adjacency.
r = parse_plate([L("DL 1L"), L("3M"), L("A94495"), L("AF 2607"), L("C")])
check("two-line plate joined across background noise -> DL1LAF2607", r["vehicle_number"] == "DL1LAF2607")

# 2. Only the bottom row was recognised (top row lost to glare) + background: a short partial must come back LOW
#    confidence so the server escalates to Ollama instead of saving AF2607.
r = parse_plate([L("AF 2607", 0.997), L("3M", 0.9), L("A94495", 0.9)])
check("short partial is returned...", r["vehicle_number"] == "AF2607")
check("...but with low confidence so it escalates", r["confidence"] <= 0.35)

# 2b. A short junk fragment ("70") must NOT be joined onto AF2607 to fabricate "AF260770": only >=3-char fragments
#     join. The result stays the low-confidence partial so it escalates.
r = parse_plate([L("AF2607", 0.81), L("70", 0.8), L("3M", 0.7)])
check("junk 2-char fragment is not joined (no AF260770)", r["vehicle_number"] == "AF2607")
check("junk-join case still escalates (low conf)", r["confidence"] <= 0.35)

# 3. Clean two-line motorcycle plate, rows returned bottom-first by position -> still DL3SFU1022.
r = parse_plate([L("FU1022", 0.9, top=100), L("DL3S", 0.9, top=10)])
check("two-line bike plate joined -> DL3SFU1022", r["vehicle_number"] == "DL3SFU1022")

# 4. A confident full single-line read keeps its confidence (no penalty) — the D->O slip is fixed by the C# master
#    matcher, not here.
r = parse_plate([L("OL1LS8880", 0.907)])
check("full single-line plate keeps confidence", r["vehicle_number"] == "OL1LS8880" and r["confidence"] > 0.5)

# 5. Nothing plate-like -> null (escalates).
r = parse_plate([L("3M", 0.9), L("C", 0.8)])
check("no valid plate -> null", r["vehicle_number"] is None and r["confidence"] == 0.0)

# 6. A single clean plate with no other fragments is NOT penalised even if short.
r = parse_plate([L("DL1C1234", 0.9)])
check("short-but-sole plate is not penalised", r["vehicle_number"] == "DL1C1234" and r["confidence"] > 0.5)

# odometer: grouping spaces are joined, trip ignored
check("odometer joins grouped digits", parse_odometer([L("146 727")])["odometer_km"] == 146727)
check("odometer ignores trip", parse_odometer([L("TRIP 1234"), L("98765")])["odometer_km"] == 98765)

# odometer: the bike's tenths wheel (the "18150.7" photo) is dropped -> 18150 km, NOT 181507 (10x too high).
check("bike tenths wheel dropped -> 18150", parse_odometer([L("18150.7 km")])["odometer_km"] == 18150)
# odometer: a rotated/blurry read with O/I/S slips next to digits is fixed before parsing.
check("rotated O/I/S slips fixed -> 18150", parse_odometer([L("I8I5O.7")])["odometer_km"] == 18150)
# odometer: a space is grouping, not a decimal — the units digit is kept.
check("split units digit kept -> 146727", parse_odometer([L("14672 7")])["odometer_km"] == 146727)

# receipt: station is the brand, not the fuel-type line; bill + amount read
r = parse_receipt([L("IndianOil"), L("Fuel :E20 PETROL"), L("Bill No : 916021"), L("Total Amount: 1005.00")])
check("receipt station is the brand", r["station_name"] == "IndianOil")
check("receipt bill read", r["bill_number"] == "916021")
check("receipt amount read", r["amount"] == 1005.0)

print("\nAll parsing tests passed.")
