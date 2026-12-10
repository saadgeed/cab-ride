# Cab Ride - drive the recorded track

A browser game that lets you drive along the track and stations of a recorded cab-ride video.
Your speed decides how fast the video's frames go by, so you can accelerate, brake, stop at a
platform and reverse. A driver's desk with working instruments sits along the bottom.

**[Download for Windows](https://github.com/saadgeed/cab-ride/releases/latest)**: get
`CabRide-Setup.exe` (76 KB) from the latest release and run it.

## Install on Windows

Run `CabRide-Setup.exe` and click **Install**. It downloads the game (about 160 MB) from GitHub.
No administrator rights are needed: it installs for the current user in
`%LOCALAPPDATA%\Programs\Cab Ride`, adds Cab Ride to the
Start menu and, if ticked, to the desktop. The game opens in its own Microsoft Edge window
(Chrome if Edge is missing). Remove it from **Settings > Apps > Installed apps**.

The setup file is not code-signed, so on a downloaded copy Windows may show "Windows protected
your PC". Click **More info**, then **Run anyway**.

For IT deployment: `CabRide-Setup.exe /S [/D=folder] [/nodesktop]` installs silently, and
`"%LOCALAPPDATA%\Programs\Cab Ride\CabRide.exe" /uninstall /S` removes it silently.

## Play without installing

Double-click `index.html` (Chrome or Edge). Keep `track_even.mp4`, `track_odd.mp4` and
`track_data.js` next to it.

If the page says it cannot load the video, serve the folder instead and open
<http://localhost:8765/>:

```powershell
python tools/serve.py
```

| Key | Action |
| --- | --- |
| Up arrow | Power |
| Down arrow | Brake. Once stopped, release and hold again to reverse |
| Space | Emergency brake |
| H | Horn |
| S | Smooth motion on/off |
| M | Sound on/off |
| R | Restart at the beginning |

## How it works

- The route is stored as one picture for every metre of track, split over two video files:
  `track_even.mp4` holds pictures 0, 2, 4, ... and `track_odd.mp4` holds 1, 3, 5, ...
- `track_data.js` gives the picture spacing, the picture count, the file names and the two
  platform zones.
- `index.html` keeps the train's position and speed and shows the two files on two stacked
  layers. Each layer is zoomed by the distance the train has moved away from its picture and
  the two are cross-faded, so a layer only swaps its picture while it is invisible. Moving
  forward, the browser plays both files itself at a rate tied to the train speed; when
  crawling or reversing, the layers jump from picture to picture instead.
- The desk is an SVG drawn in the page.

Speeds and distances are estimates: the scale assumes overhead-line masts 60 m apart
(`MAST_SPACING` in `tools/build_track_data.py`).

## Building the installer

```powershell
python installer/build.py --repo OWNER/NAME
```

This writes three files to `dist\`:

| File | Size | What it is |
| --- | --- | --- |
| `CabRide-Setup.exe` | under 100 KB | The setup to share. It downloads the game files from the GitHub release, checks them, and installs them |
| `CabRide-files.bin` | about 160 MB | The game files. Upload this to the GitHub release tagged `v1.0.0` of OWNER/NAME |
| `CabRide-Setup-Offline.exe` | about 160 MB | Everything in one file, for PCs that cannot reach GitHub |

The small setup only accepts the exact `CabRide-files.bin` built with it, so upload the pair
from the same build. A changed game needs a new release tag (`--tag v1.0.1`) and a new setup.
The repository must be public, so that people can download the release without signing in.

The download resumes where it stopped if the connection drops or setup is closed, works through
company proxies, and a damaged download is fetched again. Without `--repo`, only the offline
installer and the game files are built.

The build needs only Python with Pillow: the two small programs in `installer\` (the setup
window, and `CabRide.exe`, which opens the game and uninstalls it) are compiled with the C#
compiler that comes with Windows (.NET Framework 4).

## Rebuilding from a source video

The source was a screen recording with repeated and out-of-order frames and only one real
picture about every 4.4 m. The tools clean that up (Python with `opencv-python`, `numpy`,
`scipy`, plus `ffmpeg` on the PATH):

```powershell
# 1. drop exact repeats
ffmpeg -i SOURCE.mp4 -an -vf "mpdecimate,setpts=N/30/TB" -r 30 -c:v libx264 -crf 21 -g 5 -bf 0 tools/work/decimated.mp4
# 2. slit-scans of two sky rows (masts show up as curves)
python tools/slitscan.py tools/work 250 120
# 3. solve every frame's position on the track, fix the order -> tools/work/solved.json
python tools/build_track_data.py
# 4. synthesise a picture every metre with optical flow (about 20 minutes)
#    -> tools/work/track_1m.mp4, then track_even.mp4, track_odd.mp4 and track_data.js
python tools/interpolate.py SOURCE.mp4
```

Step 3 has values read off this particular video (vanishing point, platform frame ranges);
they need adjusting for another recording.
