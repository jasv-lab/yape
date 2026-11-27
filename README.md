# yape

*Yet another photo editor.* A personal desktop photo editor for JPEGs and TIFFs: fast culling, tags and
collections, non-destructive color editing with profiles and film simulations, panorama stitching — and an MCP
server so Claude can help cull, categorize and edit.

A .NET 10 host (Kestrel on 127.0.0.1 + a Photino desktop window) with an Angular UI, like
[yadbc](https://github.com/jasv-lab/yadbc). Windows first; Linux later.

Status: library, culling and develop: folders, scanning, thumbnails, grid; pick / reject / stars / labels with
undo and XMP sidecars, bursts and hints, photo view and survey; an Edit panel with live preview (exposure, tone,
white balance, color, clarity, sharpening, vignette, grain), 12 built-in looks plus your own .cube LUTs, Auto,
histogram, crop / rotate / straighten, smooth zoom, full screen, copy/paste edits, export to JPEG or 16-bit TIFF;
gradient, radial and AI (subject, background, sky) masks for local adjustments, background blur from a depth
model, single-photo HDR; panorama stitching and merging frames (OpenCV): HDR from brackets, long exposure,
removing moving things, 2× upscaling from a burst, night-sky stacking; an MCP server so Claude can cull (contact
sheets of bursts), mark, edit, stitch, merge and export, with its changes undoable. Next: collections. Design: [docs/design.md](docs/design.md) ·
UI: [docs/ui.md](docs/ui.md).

## Layout

```
src/Yape.Host/   .NET host — modules by domain: Hosting/, Library/, Culling/, Develop/
tests/           backend tests: dotnet test yape.slnx
web/             Angular (zoneless) + CDK + Tailwind; builds into src/Yape.Host/wwwroot
dev/             packaging scripts, icon generator
docs/            design docs
```

## Run from source

```bash
npm --prefix web ci && npm --prefix web run build
dotnet run --project src/Yape.Host
```

## Develop

Live-reloading UI inside the desktop window:

```bash
npm --prefix web start                         # ng serve on :4200, proxies /api and /ws to :5189
YAPE_DEV_URL=http://localhost:4200 dotnet run --project src/Yape.Host
```

Without a window (debug in any browser): `YAPE_HEADLESS=1 dotnet run --project src/Yape.Host` prints a
`http://127.0.0.1:5189/#token=…` URL.

| Variable | Effect |
|---|---|
| `YAPE_HEADLESS=1` | No window; serve on a fixed port and print the URL |
| `YAPE_DEV_URL` | Window loads this URL (ng serve) instead of the built UI |
| `YAPE_PORT` | Fixed backend port (default: random, or 5189 in headless/dev mode — yadbc uses 5179) |
| `YAPE_DATA_DIR` | Where settings and the catalog live (default `%APPDATA%\yape`; caches in `%LOCALAPPDATA%\yape\cache`). AI models are read from `<dir>\models`, falling back (read-only) to `%LOCALAPPDATA%\yape\models`; downloads go to `<dir>\models` |
| `YAPE_UPDATE_SOURCE` | A folder or URL with a Velopack feed instead of GitHub releases, for testing updates |

Sample photos: `python dev/make-samples.py 240` writes synthetic landscapes with real EXIF (bursts, portrait
via orientation, a few TIFFs) into `dev/photos` (git-ignored); add that folder in the app. Headless, there's no
folder dialog: the app asks for a path instead.

Tests: `dotnet test yape.slnx` (backend; makes its own JPEG/TIFF fixtures) · `npx --prefix web ng test --watch=false`
(web) · formatting: `npx --prefix web prettier --check "src/**/*.{ts,html,css}"`.

## Release

Tag `v1.2.3`: CI builds the Windows installer and the Linux AppImage and attaches both to a GitHub release;
installed copies update themselves from there. Locally (output in `dist/release`):

```bash
powershell -ExecutionPolicy Bypass -File dev/package-windows.ps1 -Version 0.1.0
```

## Claude (MCP)

Ctrl+K → *MCP server for Claude…*: switch it on and copy the `claude mcp add …` line into a terminal (once; the
token is kept in the OS credential store). Then ask Claude Code things like "go through the Iceland bursts, pick
the sharpest frame of each and reject the rest" or "give the picks from day 2 a warm film look". While Claude
works, a pill in yape's top bar counts its changes; ↶ undoes the latest.

## Privacy

yape doesn't send anything anywhere. It reads the folders you add, writes XMP sidecars next to your photos and
exports where you tell it to, and checks GitHub releases for updates. AI masks download their model from
Hugging Face once, when you say yes; the photos never leave your machine. Its MCP server (off until you switch
it on) listens on this machine only, for an AI client you connect yourself. No telemetry: yape switches off ONNX
Runtime's Windows telemetry (on by default in its builds). On Windows, AI masks run through DirectML, Microsoft's
GPU library, whose license says it may send usage data to Microsoft; yape has no switch for that — set
`YAPE_AI_CPU=1` to keep AI masks off DirectML altogether. Licenses of bundled components are in `licenses/`.
