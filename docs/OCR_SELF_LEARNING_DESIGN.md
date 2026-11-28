# Self-learning OCR — design

Goal: make fuel-capture OCR accuracy improve over time **without shipping a new APK for every fix**, and without evidence
images ever leaving the organisation's network.

This is a design document, not yet implemented. It is phased so the highest-value, lowest-risk part (Phase 1) can ship
first and on its own.

---

## 1. The core principle: learn on the server, not in the app

OCR runs in two places today:

| Where | What | Can it learn without an APK? |
|---|---|---|
| **On the phone** | Google ML Kit text OCR, bundled in the APK. Produces the instant pre-fill. | **No** — changing it needs an app release. |
| **On the server** | qwen2.5vl:7b via Ollama on the office PC (`OllamaVisionClient` → `/api/chat`). Re-reads every image in the Workers `VerificationProcessor`. | **Yes** — model, prompt and rules all live server-side. |

So every accuracy improvement we can move to the **server** reaches every phone immediately, with no rebuild and no
upload. The on-device ML Kit read stays as a fast offline pre-fill only; it does not need to be the source of truth.

Today the server OCR is **advisory** — it re-reads the image, compares against what the employee submitted, and *flags*
disagreements (`AppFuelOCRResult.AgreesWithFinal`, the `OCR_DISAGREEMENT` rule). The central idea of this design is to let
the server also **correct** — using history and, later, a fine-tuned model — and to log every correction so nothing is
hidden.

---

## 2. The training data already exists

No new capture is needed. Three tables already record a complete, labelled history linking each image to what OCR read
and to what a human finally accepted:

- **`AppFuelOCRResult`** — one row per OCR read: `FieldName`, `Source` (1 device / 2 server / 3 manual), `DetectedText`,
  `NormalizedValue`, `Confidence`, `AgreesWithFinal`, `ModelName`, `DurationMs`, `EvidenceID` (→ the image).
- **`AppFuelCorrectionAudit`** — one row per human correction: `FieldName`, `DetectedValue`, `OldValue`, `NewValue`,
  `CorrectionStage` (`Device` = driver fixed before submit, `Review` = reviewer fixed after), `CorrectedByEmployeeID`.
- **`AppFuelTransaction`** + **`AppEvidence`** — the final accepted values (with per-field confidence/source) and the
  stored image (path, SHA-256, perceptual hash).

A single join over these gives, for every field of every fill: **the image → each model's read + confidence → the value
a human trusted.** That is exactly the (input, label) pair a learning loop needs. The live example that prompted this —
odometer read `9244`, corrected to `92441` by Sandeep; rate `86.48` vs `86.98` — is already sitting in these tables.

Success metric is also already computed: the share of server reads where `AgreesWithFinal = 1`, and the rate of
`AppFuelCorrectionAudit` rows per fill. Both should trend up / down as the loop learns.

---

## 3. Phase 1 — Deterministic self-correction from history (no APK, highest ROI)

Use the data the system already holds to **validate and repair** a server OCR read before it becomes the answer. This is
plain server code + settings — no model training. It would have caught both errors in the live example.

Hook point: `VerificationProcessor.FuelOcrAsync` / `FuelEvaluation.RunAsync` (Workers), where server OCR values are picked
and the fuel rules run. Add a correction pass that, per field, prefers the value most consistent with history and
arithmetic, writes the chosen value, and records an `AppFuelCorrectionAudit` row with `CorrectionStage = 'Review'` and a
machine reason (full transparency — nothing silent).

Concrete rules:

- **Odometer** — reject a reading that is **below the vehicle's last accepted odometer** or whose **digit count is lower**
  than the last reading's magnitude (e.g. 4 digits when the vehicle is in the 90,000s). When several OCR candidates exist,
  pick the plausible one; when only a too-short one exists, hold for review / request a better read. *(Catches 9244.)*
- **Rate / Quantity / Amount** — pick the trio where **rate × quantity ≈ amount** (the `FUEL_CALC_TOLERANCE` check already
  exists); if one field disagrees, recompute it from the other two. Snap rate to the plausible **per-station, recent CNG /
  petrol rate band** built from history. *(176.92 ÷ 2.034 = 86.98, so 86.48 is rejected automatically.)*
- **Vehicle number** — prefer a full-plate read (`HR29AZ0255`) over a receipt's short field (`0255`); confirm against the
  vehicle master. *(Already partly done via the pick order; formalise it.)*
- **Rate band / odometer limits** are **settings-driven** (`AppSettings`, via `usp_AppSettings_Set`) so thresholds change
  with no redeploy and no rebuild.

Guardrails: an auto-correction never suppresses a fraud rule — the corrected value is still run through the full fuel rule
set, and a reviewer still sees both the raw OCR and the correction. Auto-correct only when a rule is confident; otherwise
flag for human review as today.

Effort: modest (days). Ships independently. Catches the common dropped-digit / misread cases immediately for all phones.

---

## 4. Phase 2 — Learned priors + configurable prompt (no APK, data-driven)

A nightly Workers job turns the accumulated corrections into **priors** and feeds them back into the server read:

- **Per-vehicle** odometer trajectory (expected next range, typical daily km) and its fuel type(s).
- **Per-station** recent rate history (CNG ₹/kg, petrol ₹/L).
- **Common OCR error patterns** mined from `AppFuelCorrectionAudit` (e.g. "trailing digit dropped on this cluster style",
  "9 read as 4"), used both to bias correction and as few-shot hints.
- Make `OllamaVisionClient.Prompt(kind)` **configurable** (move the prompt strings into `AppSettings`) so we can add
  learned field hints / examples to the model prompt as a **settings change — no redeploy**.

These priors are passed into the Phase 1 correction pass and into the prompt, so the system gets steadily better purely
from server-side data. Track `AgreesWithFinal` and correction-rate trends on the admin dashboard as the KPI.

Effort: moderate. Still no APK, and (if the prompt stays in code rather than settings) at most a server redeploy via
`Update-Orient.ps1`, never an app release.

---

## 5. Phase 3 — Periodic on-prem fine-tuning (no APK)

When enough labelled corrections have accumulated, fine-tune the vision model itself:

- **Export** the labelled set — evidence image (from the evidence store) + corrected value (from the tables in §2) —
  entirely on the office PC where Ollama runs. **Images never leave the network**, matching the existing privacy rule.
- **Fine-tune** qwen2.5vl (e.g. a LoRA adapter) on your own hardware against those labels, focused on the hard cases
  (Indian plates, odometer clusters, CNG pump displays, IGL/HPCL receipts).
- **Swap** the model by changing `Ollama:VisionModel` in config — the app is untouched, the Workers service picks up the
  new model. Keep the old model as the `CompositeVisionOcrClient` fallback during bake-in.
- Cadence: quarterly, or after N new corrections; always validate the new model against a held-out set before switching.

Effort: this is the real ML work (data prep, training, evaluation, infra). Do it last, and only if Phases 1–2 leave a gap.

---

## 6. What stays in the app — and why that's fine

- **Capture UX + framing box + sharpness/quality gates** (the 1.0.15/1.0.16 work) — reduce bad inputs *at source*, which
  is the cheapest accuracy win. These change rarely.
- **ML Kit offline pre-fill** — gives the driver an instant value with no network. It stays fixed; it is no longer the
  authority once the server corrects.
- **Retake / type offers** (incl. the 1.0.17 odometer-rollback escalation) — the human-in-the-loop that *generates* the
  correction labels this whole loop learns from.

Because the server becomes the authority on the final value, these app pieces can stay stable while accuracy keeps
improving underneath them.

---

## 7. Risks and principles

- **Never hide fraud.** Every auto-correction is written to `AppFuelCorrectionAudit` (stage `Review`, machine reason), the
  raw OCR is kept, and the full fraud-rule set still runs on the corrected value.
- **Don't learn from bad labels.** Only use corrections that pass arithmetic/physical sanity (rate×qty≈amount; odometer
  monotonic) as training data; the HR29AZ0255 "previous 93,377" anomaly shows bad history must be reconciled, not learnt.
- **Keep it on-prem.** Priors, prompts and fine-tuning all run where Ollama already runs; no evidence leaves the network.
- **Measure.** Ship Phase 1 with the agreement/correction-rate KPI visible so each phase's effect is provable.

---

## 8. Recommended sequence

1. Ship 1.0.16 (framing/quality) + 1.0.17 (odometer retake) — fewer bad inputs, more clean labels.
2. **Phase 1** deterministic self-correction — biggest immediate accuracy gain, server-only, no APK.
3. **Phase 2** priors + configurable prompt — compounding gains from accumulated corrections.
4. **Phase 3** on-prem fine-tuning — only if a measured gap remains after 1–2.
