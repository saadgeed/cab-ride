"""Turn the analysed video into the distance table the game uses.

The source is a screen recording of a rendered fly-through: its timestamps are unreliable, and
some frames are repeated or out of order. The camera itself moves at a nearly constant speed.
So timing is ignored and every frame's position on the track is solved from the pictures:

1. Pole shifts: overhead-line masts and other poles cross the sky rows of the slit-scans
   (slitscan.py). A pole at distance Z ahead and lateral offset X appears d = f X / Z px from
   the vanishing point, so in w = 1/d space every pole on one side moves by dZ / (f X) when
   the train moves dZ. Cross-correlating rows of frames i and i+k (k = 1..3) in w-space gives
   that signed shift for each side.
2. Scale: mast crossings counted on the open line (masts MAST_SPACING m apart) convert the
   shifts of each side into metres. A rolling median keeps the mean step at the open-line
   value where pole offsets differ (curves, stations).
3. Repeats: frames whose picture is nearly identical to one of the 3 previous frames.
4. Positions: robust (Huber) least squares over all those relations, plus a weak
   constant-speed prior that carries the solution through the stations.
5. Frames are sorted by position and those not moving forward are dropped.

Outputs: tools/work/solved.json (frame order, positions, stations) and speed_profile.png
"""
import json
from pathlib import Path

import cv2
import numpy as np
from scipy import sparse
from scipy.ndimage import gaussian_filter1d, median_filter
from scipy.signal import correlate, correlation_lags
from scipy.sparse.linalg import lsqr

ROOT = Path(__file__).resolve().parent.parent
TOOLS = ROOT / "tools" / "work"

MAST_SPACING = 60.0        # m between overhead-line masts (typical high-speed line span)
X0 = 640.0                 # vanishing point column
D_MIN, D_MAX = 70.0, 600.0 # pole distances from centre used (px)
NW = 1600
W_GRID = np.linspace(1.0 / D_MAX, 1.0 / D_MIN, NW)
DW = W_GRID[1] - W_GRID[0]
MIN_STEP_M = 0.4           # frames moving less than this are treated as repeats
# platform canopies, as frame ranges of decimated.mp4 (seen in the picture)
STATIONS = [("Station A", 70, 156), ("Station B", 2425, 2515)]
DUP_DIFF = 2.0             # mean abs grey diff (half res) for a repeated picture
KS = (1, 2, 3)


def to_w(row, side):
    bg = np.median(row)
    dark = np.clip(bg - row - 12.0, 0, None)
    d = 1.0 / W_GRID
    x = X0 - d if side == "L" else X0 + d
    return gaussian_filter1d(np.interp(x, np.arange(len(row)), dark), 2.0)


LAGS = correlation_lags(NW, NW, mode="full")


def shift(a_rows, b_rows, lo, hi):
    """Signed shift s in [lo, hi] (w samples) with b(w) ~ a(w + s), and a peak quality."""
    sel = (LAGS >= lo) & (LAGS <= hi)
    c = sum(correlate(a, b, mode="full", method="fft") for a, b in zip(a_rows, b_rows))[sel]
    lags = LAGS[sel]
    i = int(np.argmax(c))
    s = float(lags[i])
    if 0 < i < len(c) - 1:
        den = c[i - 1] - 2 * c[i] + c[i + 1]
        if den < 0:
            s += 0.5 * (c[i - 1] - c[i + 1]) / den
    norm = np.sqrt(sum(a @ a for a in a_rows) * sum(b @ b for b in b_rows)) + 1e-9
    return s, float(c[i] / norm)


def poles(row, side):
    bg = np.median(row)
    xs = np.arange(len(row))
    mask = (row < bg - 35) & ((xs < X0 - 40) if side == "L" else (xs > X0 + 40))
    out, i, n = [], 0, len(row)
    while i < n:
        if mask[i]:
            j = i
            while j + 1 < n and mask[j + 1]:
                j += 1
            out.append(abs(0.5 * (i + j) - X0))
            i = j + 1
        else:
            i += 1
    return out


def count_crossings(slit, side, dc, frames):
    count, prev_in = 0, None
    for i in frames:
        inside = [v for v in poles(slit[i], side) if v <= dc]
        cur_in = max(inside) if inside else None
        if prev_in is not None and prev_in > 0.55 * dc and (cur_in is None or cur_in < 0.8 * prev_in):
            count += 1
        prev_in = cur_in
    return count


def picture_repeats(n):
    """dup[i, k-1] = True if frame i looks the same as frame i-k."""
    cap = cv2.VideoCapture(str(TOOLS / "decimated.mp4"))
    hist, dup = [], np.zeros((n, 3), bool)
    i = 0
    while True:
        ok, img = cap.read()
        if not ok:
            break
        g = cv2.resize(cv2.cvtColor(img, cv2.COLOR_BGR2GRAY), None, fx=0.5, fy=0.5,
                       interpolation=cv2.INTER_AREA).astype(np.float32)
        for k in KS:
            if len(hist) >= k:
                dup[i, k - 1] = float(np.mean(np.abs(g - hist[-k]))) < DUP_DIFF
        hist = (hist + [g])[-3:]
        i += 1
    return dup


def main():
    slits = [np.load(TOOLS / f"slit_{r}.npy") for r in (250, 120)]
    n = len(slits[0])

    # station zones: the canopy darkens the high sky row
    sky = np.array([np.median(slits[1][i]) for i in range(n)])
    station = median_filter((sky < 150).astype(float), size=15) > 0.5
    zb = np.flatnonzero(np.diff(np.concatenate([[0], station.astype(int), [0]])))
    print("station frame zones:", [(int(a), int(b)) for a, b in zip(zb[::2], zb[1::2])])

    rows = {side: [[to_w(s[i], side) for s in slits] for i in range(n)] for side in ("L", "R")}
    open_frames = [i for i in range(n) if not station[i]]
    open_pair = np.array([not station[i] and not station[min(i + 1, n - 1)] for i in range(n)])

    # 1a) first pass: 1-frame shifts in a narrow window -> metres per w unit and the mast
    #     period of each side (in w samples), from mast crossings on the open line
    kf, period = {}, {}
    for side in rows:
        s1 = np.array([shift(rows[side][i], rows[side][i + 1], -120, 150)[0] for i in range(n - 1)])
        cr = np.mean([count_crossings(slits[0], side, dc, open_frames) for dc in (260.0, 340.0)])
        wsum = np.sum(s1[open_pair[:-1]]) * DW
        kf[side] = cr * MAST_SPACING / wsum
        period[side] = MAST_SPACING / kf[side] / DW
        print(f"{side}: {cr:.0f} mast crossings, {kf[side]:.0f} m per w unit, "
              f"mast period {period[side]:.0f} samples, median 1-frame shift {np.median(s1):.1f}")

    # 1b) shifts for k = 1..3 searched within one mast period of each side
    sh = {side: np.full((n, 3), np.nan) for side in rows}
    qu = {side: np.zeros((n, 3)) for side in rows}
    for side in rows:
        lo, hi = -0.35 * period[side], 0.65 * period[side]
        for i in range(n):
            for k in KS:
                if i + k < n:
                    s, q = shift(rows[side][i], rows[side][i + k], lo, hi)
                    sh[side][i, k - 1], qu[side][i, k - 1] = s * DW, q

    # 2) metres
    meters = {side: sh[side] * kf[side] for side in rows}

    qL, qR = qu["L"], qu["R"]
    mL, mR = meters["L"], meters["R"]
    m = (mL * qL + mR * qR) / (qL + qR + 1e-9)
    q = np.maximum(qL, qR)
    # a measurement is trusted only where the two sides of the track agree
    agree = np.abs(mL - mR) < 0.3 * np.maximum(np.abs(mL), np.abs(mR)) + 0.7
    m = np.where(agree, m, np.nan)
    typical = float(np.nanmedian(m[open_pair, 0][m[open_pair, 0] > MIN_STEP_M]))
    print(f"typical step {typical:.2f} m/frame; sides agree on "
          f"{100 * np.mean(agree[open_pair]):.0f}% of open-line measurements")

    dup = picture_repeats(n)
    print("picture repeats (k=1,2,3):", dup.sum(axis=0).tolist())

    # 4) robust least squares for frame positions
    eq_i, eq_j, obs, base_w = [], [], [], []
    for i in range(n):
        for k in KS:
            j = i + k
            if j >= n:
                continue
            if dup[j, k - 1]:
                eq_i.append(i); eq_j.append(j); obs.append(0.0); base_w.append(5.0)
            elif not station[i] and not station[j] and np.isfinite(m[i, k - 1]):
                eq_i.append(i); eq_j.append(j); obs.append(m[i, k - 1])
                base_w.append(max(q[i, k - 1], 0.05) / 1.0)
    n_meas = len(obs)
    for i in range(n - 1):  # weak constant-speed prior
        eq_i.append(i); eq_j.append(i + 1); obs.append(typical); base_w.append(0.25)
    eq_i, eq_j = np.array(eq_i), np.array(eq_j)
    obs, base_w = np.array(obs), np.array(base_w)
    rows_idx = np.arange(len(obs))
    A = sparse.csr_matrix((np.concatenate([-np.ones(len(obs)), np.ones(len(obs))]),
                           (np.concatenate([rows_idx, rows_idx]), np.concatenate([eq_i, eq_j]))),
                          shape=(len(obs), n))
    w = base_w.copy()
    for it in range(8):
        Wd = sparse.diags(w)
        p = lsqr(Wd @ A, w * obs, atol=1e-10, btol=1e-10, iter_lim=20000)[0]
        r = A @ p - obs
        hub = np.where(np.abs(r) <= 1.5, 1.0, 1.5 / np.maximum(np.abs(r), 1e-9))
        w = base_w * np.sqrt(hub)
        w[n_meas:] = base_w[n_meas:]
    p = p - p[0]
    print(f"solved: median |residual| of measurements {np.median(np.abs(r[:n_meas])):.2f} m")

    # 5) sort, drop repeats
    order = np.argsort(p, kind="stable")
    keep = [order[0]]
    for i in order[1:]:
        if p[i] - p[keep[-1]] >= MIN_STEP_M:
            keep.append(i)
    keep = np.array(keep)
    dist = p[keep] - p[keep[0]]
    print(f"frames {n} -> {len(keep)} kept, {int(np.sum(np.diff(keep) < 0))} moved back in order, "
          f"route {dist[-1] / 1000:.2f} km")

    # diagnostic plot of step per output frame
    sp = np.diff(dist)
    W, H = 1400, 420
    img = np.full((H, W, 3), 255, np.uint8)
    top = max(np.percentile(sp, 99.5) * 1.1, 1)

    def P(i, v):
        return int(40 + (W - 60) * i / len(sp)), int(H - 30 - (H - 60) * min(v, top) / top)
    for i, v in enumerate(sp):
        cv2.circle(img, P(i, v), 1, (180, 180, 255), -1)
    sm = gaussian_filter1d(sp, 15)
    for i in range(1, len(sm)):
        cv2.line(img, P(i - 1, sm[i - 1]), P(i, sm[i]), (200, 60, 0), 2)
    for v in np.arange(0, top, 1.0):
        y = P(0, v)[1]
        cv2.line(img, (40, y), (W - 20, y), (230, 230, 230), 1)
        cv2.putText(img, f"{v:.0f}m", (2, y + 4), cv2.FONT_HERSHEY_SIMPLEX, 0.4, (0, 0, 0), 1)
    cv2.imwrite(str(TOOLS / "speed_profile.png"), img)

    stations = [{"name": name, "from": round(float(p[a] - p[keep[0]]), 1),
                 "to": round(float(p[b] - p[keep[0]]), 1)} for name, a, b in STATIONS]
    print("stations:", stations)
    solved = {"order": [int(k) for k in keep], "dist": [round(float(x), 2) for x in dist],
              "stations": stations}
    (TOOLS / "solved.json").write_text(json.dumps(solved))
    print("wrote tools/work/solved.json  (next: python tools/interpolate.py SOURCE_VIDEO)")


if __name__ == "__main__":
    main()
