#!/usr/bin/env python3
"""diff.py A.png B.png [OUT.png]: RMS error, PSNR, mean abs error and the share of pixels off by more than 8/255 in any channel.
OUT.png (optional) is the amplified absolute difference. Used for stock-vs-native RT parity pairs."""
import sys
import numpy as np
from PIL import Image

a = np.asarray(Image.open(sys.argv[1]).convert("RGB"), dtype=np.float32)
b = np.asarray(Image.open(sys.argv[2]).convert("RGB"), dtype=np.float32)
if a.shape != b.shape:
    sys.exit(f"size differs: {a.shape} vs {b.shape}")
d = np.abs(a - b)
rms = float(np.sqrt(np.mean((a - b) ** 2)))
psnr = 20 * np.log10(255 / rms) if rms else float("inf")
print(f"rms {rms:.3f}  psnr {psnr:.2f} dB  mae {d.mean():.3f}  >8/255: {100 * (d.max(axis=2) > 8).mean():.3f}%  max {d.max():.0f}")
if len(sys.argv) > 3:
    Image.fromarray(np.clip(d * 8, 0, 255).astype(np.uint8)).save(sys.argv[3])
