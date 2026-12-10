"""Build the game's video with one frame every SPACING metres of track.

usage: python tools/interpolate.py SOURCE_VIDEO     full rebuild
       python tools/interpolate.py --split-only     redo only the last step

The recording has a real picture only about every 4.4 m, far too few for smooth motion at
driving speeds. Using the frame positions solved by build_track_data.py (tools/work/solved.json)
this script synthesises a view at every SPACING metres:

  - dense optical flow (OpenCV DIS) is computed both ways between each pair of neighbouring
    real frames;
  - each in-between view warps both neighbours part of the way along the flow and blends them;
  - where forward and backward flow disagree over much of the picture (objects very close to
    the camera, e.g. platform columns), the flow is pulled back towards a plain zoom so the
    result degrades to a soft cross-fade instead of bending straight structures.

The frames are streamed to ffmpeg as tools/work/track_1m.mp4. The last step splits that into
the two files the game plays on its two layers, track_even.mp4 (frames 0, 2, 4, ...) and
track_odd.mp4 (frames 1, 3, 5, ...), and writes track_data.js.
"""
import json
import shutil
import subprocess
import sys
import time
from multiprocessing import Pool
from pathlib import Path

import cv2
import numpy as np

ROOT = Path(__file__).resolve().parent.parent
WORK = ROOT / "tools" / "work"

SPACING = 1.0            # metres between output frames
MASTER = "track_1m.mp4"  # all frames in one file, kept in tools/work
LAYERS = ("track_even.mp4", "track_odd.mp4")   # what the game plays
LAYER_FPS = 10           # nominal rate of the layer files (the game sets the real rate)
FPS = 30
W, H = 1216, 644
FOE_X, FOE_Y = 640.0, 332.0   # vanishing point of the track
ZREF = 90.0              # depth (m) of the plain-zoom fallback
PROCESSES = 12
BATCH = 24               # frame pairs per batch (bounds memory)

_g = {}


def _init():
    cv2.setNumThreads(1)
    gx, gy = np.meshgrid(np.arange(W, dtype=np.float32), np.arange(H, dtype=np.float32))
    _g.update(gx=gx, gy=gy, dis=cv2.DISOpticalFlow_create(cv2.DISOPTICAL_FLOW_PRESET_MEDIUM))


def _fb_error(fa, fb):
    gx, gy = _g["gx"], _g["gy"]
    back = cv2.remap(fb, gx + fa[..., 0], gy + fa[..., 1], cv2.INTER_LINEAR, borderMode=cv2.BORDER_REPLICATE)
    return np.sqrt(((fa + back) ** 2).sum(axis=2))


def _synth(a, b, f01, f10, t):
    gx, gy = _g["gx"], _g["gy"]
    ft0 = -(1 - t) * t * f01 + t * t * f10
    ft1 = (1 - t) * (1 - t) * f01 - t * (1 - t) * f10
    x0, y0 = gx + ft0[..., 0], gy + ft0[..., 1]
    x1, y1 = gx + ft1[..., 0], gy + ft1[..., 1]
    w0 = cv2.remap(a, x0, y0, cv2.INTER_LINEAR, borderMode=cv2.BORDER_REPLICATE).astype(np.float32)
    w1 = cv2.remap(b, x1, y1, cv2.INTER_LINEAR, borderMode=cv2.BORDER_REPLICATE).astype(np.float32)
    v0 = ((x0 >= 0) & (x0 <= W - 1) & (y0 >= 0) & (y0 <= H - 1)).astype(np.float32)
    v1 = ((x1 >= 0) & (x1 <= W - 1) & (y1 >= 0) & (y1 <= H - 1)).astype(np.float32)
    k0, k1 = (1 - t) * (v0 + 0.02), t * (v1 + 0.02)
    img = (w0 * k0[..., None] + w1 * k1[..., None]) / (k0 + k1)[..., None]
    return np.clip(img + 0.5, 0, 255).astype(np.uint8)


def work(task):
    path0, path1, ts, step = task
    a = cv2.imread(path0)
    if not any(t > 0.02 for t in ts):
        return [a.tobytes() for _ in ts], 0.0
    b = cv2.imread(path1)
    gx, gy, dis = _g["gx"], _g["gy"], _g["dis"]
    g0, g1 = cv2.cvtColor(a, cv2.COLOR_BGR2GRAY), cv2.cvtColor(b, cv2.COLOR_BGR2GRAY)
    f01, f10 = dis.calc(g0, g1, None), dis.calc(g1, g0, None)

    # how far can the flow be trusted?
    err = np.maximum(_fb_error(f01, f10), _fb_error(f10, f01))
    rel = cv2.GaussianBlur(np.exp(-(err / 4.0) ** 2), (0, 0), 5)
    bad = float((rel < 0.5).mean())
    soft = float(np.clip((bad - 0.35) / 0.25, 0.0, 1.0))
    soft = soft * soft * (3 - 2 * soft)
    if soft > 0:
        s = step / max(ZREF - step, 1.0)
        p01 = np.dstack([(gx - FOE_X) * s, (gy - FOE_Y) * s]).astype(np.float32)
        p10 = -p01 / (1 + s)
        keep = (1 - soft * (1 - rel))[..., None]
        f01 = p01 + keep * (f01 - p01)
        f10 = p10 + keep * (f10 - p10)

    out = []
    for t in ts:
        out.append(a.tobytes() if t <= 0.02 else b.tobytes() if t >= 0.98 else _synth(a, b, f01, f10, t).tobytes())
    return out, soft


def main():
    src = sys.argv[1]
    solved = json.loads((WORK / "solved.json").read_text())
    order, dist = solved["order"], np.array(solved["dist"])
    n_src, length = len(order), float(dist[-1])

    raw = WORK / "frames_raw"
    shutil.rmtree(raw, ignore_errors=True)
    raw.mkdir(parents=True)
    subprocess.run(["ffmpeg", "-v", "error", "-y", "-i", src, "-an", "-vf", "mpdecimate",
                    "-fps_mode", "passthrough", "-q:v", "2", str(raw / "f_%05d.jpg")],
                   check=True, stderr=subprocess.DEVNULL)
    n_raw = len(list(raw.glob("f_*.jpg")))
    assert max(order) < n_raw, f"solved.json refers to frame {max(order)} but only {n_raw} were extracted"
    path = lambda i: str(raw / f"f_{order[i] + 1:05d}.jpg")

    # output positions and the pair of real frames each one falls between
    n_out = int(np.floor(length / SPACING)) + 1
    targets = np.arange(n_out) * SPACING
    seg = np.clip(np.searchsorted(dist, targets, side="right") - 1, 0, n_src - 2)
    tasks = []
    for i in range(n_src - 1):
        sel = targets[seg == i]
        if len(sel):
            step = float(dist[i + 1] - dist[i])
            tasks.append((path(i), path(i + 1), [float((x - dist[i]) / step) for x in sel], step))
    print(f"{n_src} real frames over {length:.0f} m -> {n_out} frames every {SPACING} m "
          f"({len(tasks)} frame pairs)", flush=True)

    enc = subprocess.Popen(["ffmpeg", "-v", "error", "-y", "-f", "rawvideo", "-pix_fmt", "bgr24",
                            "-s", f"{W}x{H}", "-r", str(FPS), "-i", "-", "-c:v", "libx264",
                            "-preset", "medium", "-crf", "22", "-g", "6", "-bf", "0",
                            "-pix_fmt", "yuv420p", "-movflags", "+faststart", str(WORK / MASTER)],
                           stdin=subprocess.PIPE)
    t0, written, softened = time.time(), 0, 0
    with Pool(PROCESSES, initializer=_init) as pool:
        for k in range(0, len(tasks), BATCH):
            for frames, soft in pool.map(work, tasks[k:k + BATCH]):
                softened += soft > 0.5
                for f in frames:
                    enc.stdin.write(f)
                written += len(frames)
            if (k // BATCH) % 10 == 0:
                print(f"  {written}/{n_out} frames, {time.time() - t0:.0f}s", flush=True)
    enc.stdin.close()
    enc.wait()
    shutil.rmtree(raw)
    assert written == n_out, (written, n_out)
    print(f"{written} frames in {time.time() - t0:.0f}s, {softened} of {len(tasks)} pairs softened", flush=True)
    split()


def split():
    """tools/work/track_1m.mp4 -> track_even.mp4 + track_odd.mp4 + track_data.js"""
    solved = json.loads((WORK / "solved.json").read_text())
    master = WORK / MASTER
    n = int(subprocess.run(["ffprobe", "-v", "error", "-select_streams", "v:0", "-count_packets",
                            "-show_entries", "stream=nb_read_packets", "-of", "csv=p=0", str(master)],
                           check=True, capture_output=True, text=True).stdout.strip().strip(","))
    tmp = [WORK / ("new_" + name) for name in LAYERS]
    enc = ["-r", str(LAYER_FPS), "-c:v", "libx264", "-preset", "veryslow", "-crf", "26", "-g", "24", "-bf", "3",
           "-pix_fmt", "yuv420p", "-movflags", "+faststart"]
    graph = (f"[0:v]split=2[a][b];[a]select='not(mod(n\\,2))',setpts=N/{LAYER_FPS}/TB[e];"
             f"[b]select='mod(n\\,2)',setpts=N/{LAYER_FPS}/TB[o]")
    subprocess.run(["ffmpeg", "-v", "error", "-y", "-i", str(master), "-an", "-filter_complex", graph,
                    "-map", "[e]", *enc, str(tmp[0]), "-map", "[o]", *enc, str(tmp[1])], check=True)
    for t, name in zip(tmp, LAYERS):
        for attempt in range(20):       # an older copy may be open in a browser for a moment
            try:
                t.replace(ROOT / name)
                break
            except PermissionError:
                time.sleep(0.5)
        else:
            raise SystemExit(f"could not replace {name}: close the game tab, then move {t} over it")
    data = {"fps": LAYER_FPS, "spacing": SPACING, "frames": n, "videos": list(LAYERS),
            "stations": solved["stations"]}
    (ROOT / "track_data.js").write_text("window.TRACK_DATA = " + json.dumps(data) + ";\n")
    sizes = ", ".join(f"{name} {(ROOT / name).stat().st_size / 1e6:.0f} MB" for name in LAYERS)
    print(f"{n} frames -> {sizes}; wrote track_data.js")


if __name__ == "__main__":
    if sys.argv[1:] == ["--split-only"]:
        split()
    else:
        main()
