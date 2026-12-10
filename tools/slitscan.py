"""Build slit-scan images: one image row per video frame, taken from a fixed row of the video.

Masts sweep outward across a fixed sky row as the train passes them, which makes them easy
to count. Writes tools/slit_<row>.npy (frames x width, grey) and a PNG preview strip.
usage: python slitscan.py OUT_PNG_DIR [row ...]
"""
import sys
from pathlib import Path

import cv2
import numpy as np

ROOT = Path(__file__).resolve().parent.parent
VIDEO = ROOT / "tools" / "work" / "decimated.mp4"


def main():
    out_dir = Path(sys.argv[1])
    rows = [int(r) for r in sys.argv[2:]] or [250]
    cap = cv2.VideoCapture(str(VIDEO))
    strips = {r: [] for r in rows}
    while True:
        ok, img = cap.read()
        if not ok:
            break
        g = cv2.cvtColor(img, cv2.COLOR_BGR2GRAY)
        for r in rows:
            strips[r].append(g[r - 1:r + 2].mean(axis=0))
    for r in rows:
        s = np.array(strips[r], np.float32)
        np.save(ROOT / "tools" / "work" / f"slit_{r}.npy", s)
        # preview: frames 0..end stacked vertically, split into 4 columns of chunks
        n = len(s)
        chunk = (n + 3) // 4
        cols = []
        for k in range(4):
            part = s[k * chunk:(k + 1) * chunk]
            part = np.pad(part, ((0, chunk - len(part)), (0, 0)))
            cols.append(cv2.resize(part, (part.shape[1] // 3, chunk // 2), interpolation=cv2.INTER_AREA))
            cols.append(np.full((chunk // 2, 6), 255, np.float32))
        cv2.imwrite(str(out_dir / f"slit_{r}.png"), np.hstack(cols).clip(0, 255).astype(np.uint8))
        print(r, s.shape)


if __name__ == "__main__":
    main()
