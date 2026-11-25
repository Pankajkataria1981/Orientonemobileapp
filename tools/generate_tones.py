#!/usr/bin/env python3
"""
Synthesises the three notification tones of the Android app (no third-party audio):

    tone_normal.wav     orient_normal     one soft 880 Hz chime
    tone_important.wav  orient_important  rising two-note chime 660 Hz -> 990 Hz, played twice
    tone_emergency.wav  orient_emergency  fast alternating 1200/900 Hz pulses (~1.6 s)

Output: 16-bit PCM mono 22.05 kHz WAV files in src/Orient.Mobile/Platforms/Android/Resources/raw.
Only the Python standard library is used. Re-run after changing a tone:

    python tools/generate_tones.py
"""
import math
import os
import struct
import wave

RATE = 22050
OUT = os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "src", "Orient.Mobile", "Platforms", "Android", "Resources", "raw")


def note(freq, seconds, volume=0.6, harmonics=(1.0, 0.25, 0.08)):
    """A sine note with a few soft harmonics and a short attack / exponential release envelope."""
    n = int(RATE * seconds)
    attack = max(1, int(RATE * 0.008))
    samples = []
    for i in range(n):
        t = i / RATE
        env = min(1.0, i / attack) * math.exp(-3.0 * t / seconds)
        v = sum(a * math.sin(2 * math.pi * freq * (k + 1) * t) for k, a in enumerate(harmonics))
        samples.append(volume * env * v / sum(harmonics))
    return samples


def silence(seconds):
    return [0.0] * int(RATE * seconds)


def write(name, samples):
    os.makedirs(OUT, exist_ok=True)
    path = os.path.join(OUT, name)
    peak = max(1e-9, max(abs(s) for s in samples))
    scale = 0.9 / peak if peak > 0.9 else 1.0
    with wave.open(path, "wb") as w:
        w.setnchannels(1)
        w.setsampwidth(2)
        w.setframerate(RATE)
        w.writeframes(b"".join(struct.pack("<h", int(max(-1.0, min(1.0, s * scale)) * 32767)) for s in samples))
    print(f"{path}: {len(samples) / RATE:.2f} s")


def main():
    write("tone_normal.wav", note(880, 0.45, 0.5))
    important = note(660, 0.18) + note(990, 0.30) + silence(0.12) + note(660, 0.18) + note(990, 0.30)
    write("tone_important.wav", important)
    emergency = []
    for _ in range(4):
        emergency += note(1200, 0.16, 0.8, (1.0, 0.4, 0.2)) + note(900, 0.16, 0.8, (1.0, 0.4, 0.2)) + silence(0.07)
    write("tone_emergency.wav", emergency)


if __name__ == "__main__":
    main()
