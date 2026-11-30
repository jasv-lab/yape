# yape — design (draft v0)

*Yet another photo editor.* A personal desktop photo editor: cull, categorize and color-edit JPEGs and TIFFs fast,
with profiles and film simulations, stitching, and an MCP server so Claude can do the tedious parts with you.
Status: draft, nothing built yet. Same shape as yadbc; this document records where yape differs and why.
UI and interaction design: [ui.md](ui.md).

Windows first; Linux later. Libraries are chosen to be cross-platform, and the few OS-specific pieces sit behind
small interfaces (§11).

## 1. Goals and non-goals

**Goals**
- **Culling that keeps up:** a folder of 800 frames from a trip is reviewable in minutes — instant thumbnails,
  bursts grouped, the soft and the blinked ones pointed out, keyboard only.
- **Catchy with little effort:** good-looking profiles and film simulations as a starting point, a handful of
  sliders on top, an Auto that's actually decent.
- **Non-destructive:** originals are never written. An edit is a recipe; pixels exist only on export.
- **MCP-first AI:** Claude can see photos (thumbnails, contact sheets, rendered previews), rate, tag, apply looks
  and export, and you watch it happen in the window and can undo it.
- Preview equals export: what you see at 100 % is what the file gets.

**Non-goals for v1**
- RAW and HEIC. JPEG and TIFF only — but the pipeline is linear float from day one, so RAW (LibRaw) can slot in
  as another decoder without changing the edit model.
- Local adjustments (brushes, masks, AI subject masks), healing/clone. Global edits first — local adjustments
  are planned next (§6, *Local adjustments*); healing/clone stays out. *(Since built: masks, and spot heal for
  specks and dust — §6, *Spot heal*. Free clone/heal brushes for bigger objects stay out.)*
- Import/copy into a managed library, cloud sync, mobile. Photos stay where they are.
- An in-app AI chat. MCP first, like yadbc.

## 2. Architecture

```
┌──────────────────────── yape.exe (one process) ────────────────────────┐
│  Photino window (WebView2 on Windows)                                   │
│     └─ Angular app (static files served by Kestrel)                     │
│            │  HTTP + one WebSocket, per-launch token                    │
│  Kestrel on 127.0.0.1:<random>                                          │
│     ├─ Library     folders, scan, catalog, thumbnails, EXIF            │
│     ├─ Culling     ratings/flags, bursts, duplicates, quality metrics   │
│     ├─ Organizing  tags, collections, (later) semantic search           │
│     ├─ Develop     recipes, renderer, profiles & film sims, Auto        │
│     ├─ Stitching   panoramas → derived photos                           │
│     ├─ Export      presets, sizes, output color space, watermark        │
│     └─ Mcp         MCP endpoint over the same services (own port)       │
└─────────────────────────────────────────────────────────────────────────┘
        │ libvips (decode/resize/ICC/encode) · OpenCV (stitching, metrics)
        ▼
    your photo folders (read-only) · %AppData%\yape (catalog) · %LocalAppData%\yape (caches)
```

Taken over from yadbc unchanged: .NET 10 host + Photino window, Kestrel on loopback with a per-launch token and
Host-header check, Angular (zoneless) + CDK + Tailwind, no Angular Material, RxJS for orchestration and signals at
the template boundary, modules by domain, SQLite (WAL) for state, Velopack self-updates (Windows installer +
Linux AppImage), MCP on its own fixed port with a persisted bearer token, off by default.

## 3. Library and catalog

- **Folders, not imports.** You add a folder; yape scans it (recursively; dot-folders and hidden/system files
  skipped) and leaves the files where they are. Library folders never overlap — a folder inside one already
  added, or containing one, is refused — so every photo has exactly one home for its ratings and edits.
- **Scan** (`Library/Scanner.cs`): every folder on start, a new one when added, and on *Rescan*. An unchanged
  file (same size and modification time) costs only the directory listing; a new or changed one gets a
  **fingerprint** — SHA-256 of size + first and last 64 KB, cheap enough for thousands of files — and its EXIF
  read. A file renamed in the folder, or moved in from another library folder, is matched by fingerprint and
  keeps its catalog row. A vanished file is marked *missing*, not deleted, so it can still be matched when it
  turns up elsewhere; a copy of a photo that still exists is a photo of its own. 240 files scan in ~1.5 s.
- File watching is deferred: start-up scan + *Rescan* cover it for now (`FileSystemWatcher` on big trees hits
  inotify limits on Linux anyway).
- **Catalog** = SQLite at `%AppData%\yape\yape.db`: photos, EXIF digest, ratings/flags/labels, tags,
  collections, recipes and their history, quality metrics, burst groups. Small enough to back up.
- **Caches** at `%LocalAppData%\yape\cache` (safe to delete, rebuilt on demand): thumbnails, later decoded
  proxies and embeddings. Thumbnails are keyed by fingerprint, so a moved photo reuses them and an edited one
  gets new ones. *Later:* pruning thumbnails whose fingerprint no longer exists in the catalog.
- **Thumbnails** (`Library/Thumbnails.cs`): 480 px (grid) and 1600 px (quick full-window look) on the long
  edge, sRGB JPEG q82, made by libvips' `thumbnail`: a JPEG is decoded straight at 1/2, 1/4 or 1/8 scale, so
  a 24 MP file is never decoded at full size; EXIF orientation applied; the embedded ICC profile (P3, Adobe
  RGB, ProPhoto) converted to sRGB, untagged taken as sRGB; 16-bit and float TIFFs come out 8-bit. Rendered on
  demand (what's on screen) and in the background after a scan (two at a time, so the grid's own requests
  stay quick); 240 grid thumbnails in ~9 s. libvips' operation cache is off, so it never holds a photo's file
  open (on Windows that would block renaming it in Explorer). *Later:* show the embedded EXIF thumbnail while
  the real one renders.
- Served at `/img/thumb/{id}?s=480&v=<fingerprint>&token=…` — the token is in the query because `<img>` can't
  send headers, and the fingerprint lets the browser cache them for good.
- EXIF via MetadataExtractor. Orientation is applied on decode, everywhere.

### Formats
- **JPEG** — 8-bit, any embedded ICC profile (sRGB, Display P3, Adobe RGB); none means sRGB.
- **TIFF** — the hand-off format from a RAW editor (lens-corrected, denoised, still flat): 8- and 16-bit integer
  and 32-bit float, uncompressed / LZW / ZIP, embedded ICC (often ProPhoto or Adobe RGB). First page only;
  a layered TIFF from Photoshop shows its flattened composite. A 16-bit TIFF is where the float pipeline pays
  off: it takes heavy curves and saturation without the banding an 8-bit JPEG gets.
- TIFF has no shrink-on-load, and a 24 MP 16-bit file is ~140 MB to decode, so its thumbnails come from the
  embedded preview when there is one, else from one full decode whose proxy is cached.
- **Versions stack by name:** `IMG_1234.jpg` and the `IMG_1234.tif` (or `IMG_1234-Edit.tif`) you exported from a
  RAW editor show as one stack in the grid, TIFF on top, like RAW+JPEG pairs elsewhere.

### XMP sidecars
- Rating, color label, pick/reject and tags are written to an XMP sidecar next to the photo, in the standard
  fields (`xmp:Rating`, `xmp:Label`, `dc:subject` hierarchical keywords via `lr:hierarchicalSubject`), so other
  tools (Lightroom, darktable, digiKam, Bridge) see them. The recipe goes in a `yape:` namespace in the same file,
  so a folder copied to another machine carries its edits.
- Sidecar name is `IMG_1234.jpg.xmp` (darktable / digiKam style), not `IMG_1234.xmp`: a JPEG and a TIFF with the
  same base name would otherwise share one sidecar.
- On scan, existing sidecars and XMP embedded in the file are read, so ratings from another tool come along. The
  catalog is the working copy; sidecars are written a moment after a change (debounced) and on exit.
- The sidecar is the **only** thing yape writes into a photo folder (plus the `yape-derived` folder from
  stitching). Original image files are never written.

## 4. Culling

Keys and views: [ui.md §3](ui.md). What's behind them:

- **Marks** (`Culling/MarksStore.cs`): rating 0–5, flag (pick 1 / reject -1 / none 0), color label (Lightroom's
  names: Red, Yellow, Green, Blue, Purple) on the photo's catalog row — so they follow a renamed or moved file.
  `POST /api/marks` takes any number of changes and answers with every touched photo's marks *before* and
  *after*: the UI shows a mark at once (optimistic), and **undo** is just sending the "before" back (Ctrl+Z /
  Ctrl+Y, 200 steps). Changes go out as a `marks` event, so other views (and later Claude's) stay in sync.
- **Sidecars** (`Culling/Sidecars.cs`, §3): written half a second after the last change (coalesced, flushed on
  exit), merged into an existing sidecar. On scan, a photo yape hasn't seen before gets its marks from its
  sidecar, else from XMP inside the file (Lightroom writes JPEG ratings there).
- **Analysis** (`Culling/Analyzer.cs`, background after a scan, two at a time, 240 photos in ~25 s), on a
  1024 px decode:
  - sharpness — variance of the Laplacian on grayscale. Only ever compared **within a burst** (a foggy
    landscape is "soft" next to a brick wall, so an absolute threshold would be noise);
  - clipping — share of pixels blown to white (every channel ≥ 250; a red sky with R = 255 isn't "blown") and
    crushed to black (luminance ≤ 5);
  - dHash — 64-bit difference hash for "looks alike".
  Results are stamped with fingerprint + `Analyzer.Version`, so an edited file or a changed metric is measured
  again.
- **Bursts and hints** (`Culling/Bursts.cs`), worked out when the list is built (they depend on neighbours, so
  they aren't stored): consecutive frames of one camera ≤ 2 s apart whose dHashes differ in ≤ 16 of 64 bits.
  Hints: *soft* (< 50 % of the burst's sharpest frame), *clipped* (> 2 % blown), *dark* (> 20 % crushed).
  **Suggested** frame of a burst: the sharpest one that isn't clipped. Hints are badges and a filter — they
  never flag anything themselves. *Later:* faces / closed eyes (ONNX), near-duplicates across a folder.
- **Delete rejected…** (palette): moves the rejected photos *of the current view* and their sidecars to the
  Recycle Bin / freedesktop Trash (`Culling/Trash.cs`) after a confirmation with the count; the backend checks
  each one is still rejected, whatever ids it's sent.

## 5. Organizing

- **Tags** (free-form, hierarchical with `/`), **collections** (manual) and **smart collections** (saved filters:
  rating, flag, tag, date, camera, lens, folder).
- Later: semantic search and auto-tagging with a local CLIP model (ONNX Runtime, DirectML on Windows) —
  "dog on a beach" finds it without anyone having tagged it. Embeddings live in the cache.

## 6. Develop

### Edit model
- **Recipe** = versioned JSON: crop/straighten, white balance, exposure, tone (contrast, highlights, shadows,
  whites, blacks, curve), color (vibrance, saturation, per-hue H/S/L), profile + strength, clarity, sharpening,
  vignette, grain. Every field optional; absent = neutral.
- **Profile / film simulation** = a named partial recipe plus, optionally, a 3D LUT, with a strength slider
  (0–100 %, blends LUT output with its input). Users can import `.cube` LUTs. Shipped looks get our own
  descriptive names, not camera makers' trademarks.
- **Presets** = saved partial recipes ("my street look" = profile + grain + vignette), applicable to a selection.
- **Virtual copies:** several recipes per photo; one is current.
- **History:** every change is an entry (who: you / Claude / Auto), undoable, snapshot-able.

### What's built (v1)
- **Recipe** (`Develop/Recipe.cs`): exposure (EV), contrast, highlights, shadows, whites, blacks, temperature,
  tint, vibrance, saturation, clarity, sharpening, vignette, grain. Stored as compact JSON (only moved sliders)
  in `photos.recipe` and in the sidecar (`yape:Recipe`), so a copied folder keeps its edits; a short hash of it
  names edited thumbnails in the cache and in image URLs, so a changed edit is never served stale. Crop, curve,
  per-hue mixer, looks, presets, virtual copies: next.
- **Edited thumbnails:** the grid and the photo view show the edit (rendered through the recipe, cached by
  fingerprint + recipe hash); `?original=true` gives the photo as shot (hold B).

### Renderer (one implementation for previews, thumbnails and export)
- **Decode** (`Develop/Renderer.cs`) upright to **16-bit sRGB**: JPEGs through libvips' thumbnail
  (shrink-on-load), TIFFs at their full 16 bits through the ICC conversion. (The first plan was linear
  Rec.2020 float; for JPEG/TIFF sources a 16-bit sRGB-encoded buffer indexed by a LUT gets the same result
  without 4x the memory: the linear-light math happens inside the LUT.)
- **All per-pixel color operations compile into one 3D LUT** (`Develop/ColorLut.cs`, 33^3, tetrahedral; exact
  for the identity, so an untouched photo comes out as it went in): white balance and exposure as gains in
  linear light; the tone sliders as a curve on luminance in the encoded (perceptual) domain, put back onto RGB
  as a ratio so hue is kept; vibrance / saturation on OKLab chroma; then the **highlight rolloff / gamut
  mapping**: an out-of-range color slides along a straight line in OKLab lightness–chroma at constant hue toward
  a gray anchor until it fits, instead of being clipped per channel (a boosted blue sky stays blue, doesn't go
  cyan). The anchor is the color's own clamped lightness for a near-gray (blown highlights go cleanly white;
  grays map bit-for-bit as plain clipping) and moves toward mid-gray as chroma grows (`c / (c + 0.05)`), so a
  vivid color pushed past white trades lightness for chroma: a hi-vis orange (255,110,20) at +3 EV comes out
  (255,168,129), same OKLab hue, brighter, still orange. *Why it changed (Nov 27):* the first version pulled
  toward the luminance gray in linear RGB. That keeps luminance, which at Y ≥ 1 can only be white, and its path
  bends the perceived hue: the orange went salmon pink by +1 EV (OKLab hue 45° → 33°) and white by +2. Building
  the LUT: 2-10 ms (the rolloff bisects only the out-of-range nodes).
- **Then, in C#, row-parallel**: the vignette folded into the LUT pass; clarity and sharpening as one
  luminance pass (`Develop/Detail.cs`: clarity = difference from a wide blur computed at reduced resolution,
  weighted to the midtones; sharpening = unsharp mask with a soft threshold); grain last (hashed value noise on
  cells ~1 px at 2400 px, seeded per photo, so it doesn't crawl and is the same relative size in a preview and
  an export). All radii are relative to the image's size.
- **Preview** (`POST /api/develop/{id}/preview`): the recipe on a decoded 2560 px proxy (kept for the last few
  photos), scaled to the stage's size (also kept), JPEG + histogram (in a response header, so it arrives with
  the pixels). While a slider is dragged the UI asks for half size; `switchMap` aborts the stale request.
  Measured on the sample set: **1600 px with every effect on: 45-75 ms render, 70-120 ms round trip; half
  size about 35 ms**, fast enough that the CPU renderer stays (no WebGL needed so far). A `Server-Timing`
  header breaks each preview down (lut-build, color, detail, grain, jpeg, histogram) for the dev tools.
- Lessons from measuring: libvips' RGB -> Lab -> RGB round trips (its sharpen) and chains of image operations
  for a per-pixel multiply (the vignette) cost more than the whole edit; Lanczos-shrinking 4 MP per request
  too. Background jobs (scan, analysis, thumbnail fill) yield while previews are being requested
  (`Hosting/Foreground.cs`): a startup scan alongside turned 60 ms previews into 400 ms. Workstation GC,
  low-latency mode and a thread per core from the start (`Program.cs`, csproj), as befits a desktop app.
- **Auto** (`Develop/AutoTone.cs`): gentle by design: a third of a gray-world white balance (a sunset is warm
  on purpose), half the way to a mid-gray median exposure (max 1 EV), black / white points toward the
  0.5 % / 99.5 % percentiles, +10 contrast and vibrance; capped well inside each slider. Written into the
  recipe as ordinary values.
- **100 % zoom** of an edited photo renders it once at full size (cached, like a TIFF's full view).

### Single-photo HDR (`Develop/ToneMap.cs`)
The **HDR** slider (Light, 0–100) is local tone mapping: log-luminance split into a base (self-guided filter,
windows 3 % of the long edge, edges beyond ~×1.15 kept — a looser eps (×1.4) halo'd bright clouds) and detail; the
base's extremes pulled toward its average with a soft knee — δ / (1 + |δ| / 1.2), faded in by the amount, so
midtones stay nearly as they are (a straight squeeze of every difference washed out a phone's already tone-mapped
JPEG) — the detail lifted ≤ 12 % (more lifts a JPEG's ringing), the gain
capped at ×0.2–×8. Areas whose *base* is near clipping keep their gain at 1: clipped highlights hold nothing to bring
back and would only turn flat gray (judged per pixel, JPEG noise around the threshold speckled every bright edge).
It can't recover clipped JPEG highlights — 16-bit TIFFs from a raw converter have much more to give. Looks natural at
20–50. ~70 ms on a 1024 px preview. Tests: the light/shade gap closes (> 50 % of the stops), texture kept, no halo.

### Local adjustments
**Built (v1): linear and radial masks.** `Mask` in `Develop/Recipe.cs` (kind, geometry, feather, invert, the ten
Light and Color sliders); `Recipe.Masks` (≤ 16, null when none). Recipe equality is by canonical JSON now
(records compare arrays by reference). `Renderer.MaskField` evaluates a mask per pixel: render px → pre-crop
frame px through the crop rectangle; linear = smoothstep along the start→end vector; radial = smoothstep from
the feathered core (≥ 2 % soft, so no aliasing) to the ellipse. Each mask with an effect compiles a LUT of
`Mask.Over(recipe)` (global + its sliders) and the color pass adds `α·(LUTₖ − LUT₀)` — overlapping masks add
up; one extra lookup per mask where α > 1/512 (≈ 12 ms for a 1024 px preview with one mask). The UI mirrors the
α math (`maskAlpha`) for its tint. MCP: `masks` in `edit_photos` / `render_preview` replaces the list, with kind
and keys validated.

**Built (v2): AI masks — subject (and background = subject inverted) and sky.** `Mask.Kind` `subject` / `sky`
carry no geometry. Models (`Ai/Models.cs`), both MIT (checked against the upstream repos, not just the hub tags),
downloaded on first use only after the user says yes, from URLs pinned to one upstream commit, verified by
SHA-256, into `%LocalAppData%\yape\models` (next to the cache, not in it):
- subject: **BiRefNet lite, fp16** (onnx-community/BiRefNet_lite-ONNX `model_fp16.onnx`, 114 MB, 1024² input,
  sigmoid output) — one model for GPU and CPU (see below why not fp32);
- sky: **U²-Net sky segmentation** (JianyuanWang/skyseg, from xiongzhu666/Sky-Segmentation-and-Post-processing,
  176 MB, 320² input; its first of seven outputs is already a probability — VGGT stretches it min–max, which turns a
  photo without sky into a full-strength mask of noise, so we don't) — the file VGGT uses.
Inference: ONNX Runtime 1.24.4 — on Windows the DirectML build (GPU, any DirectX 12 adapter; the last DirectML
release, Microsoft moved it to maintenance in favour of Windows ML), elsewhere the CPU build; both pinned to the
same version (`Yape.Host.csproj` picks by target runtime). Measured on an Intel Arc iGPU (Core Ultra 9 185H):

| | CPU | DirectML |
|---|---|---|
| sky (320²) | 0.5–2.4 s | ~0.1 s |
| subject, fp32 | 8–15 s | hung the device (DXGI_ERROR_DEVICE_HUNG in a fused node: a display driver reset) |
| subject, fp16 | 9–14 s | 1.2–1.4 s |

fp16 masks match fp32's within a few levels (≤ 0.17 % of pixels differ by more than 8/255, on edges), and fp16
runs on the CPU as fast as fp32 — so fp16 is the only subject model. Each process's first run is a warmup
(~5 s); the very first session on a machine compiles shaders (up to ~1 min), cached by the driver after. A model
that fails on the GPU writes `{model}.cpu-only` and is never tried there again (a hang resets the display driver;
nobody should see that twice). `YAPE_AI_GPU=1` tries every model on the GPU, `YAPE_AI_CPU=1` none (for other hardware). The upright original is squeezed to the model's square and ImageNet-normalized (both models'
upstream preprocessing). The result (`AiMaskMap`, 0–255) is a grid over the **upright original**, cached as
`cache/masks/{fingerprint}-{model}.png` and a dozen in memory; `MaskField` maps render px → crop → straightening
→ quarter turns back to it, so turning, straightening or re-cropping never recomputes a mask (tested against
libvips' own straightening). A mask is made once per photo, when it's added (`POST /api/develop/{id}/masks/{kind}`:
409 + the model when it needs downloading) or, for pasted edits, on the first render; a missing map (no model)
simply has no effect. The UI's tint for AI masks comes from `/img/mask` (the browser can't run the model).
MCP: `subject` / `sky` masks in `edit_photos` / `render_preview`; masks are made before saving; a missing model
is an error telling Claude to ask the user (yape never downloads hundreds of MB on Claude's say-so).
**Edge refinement** (`AiMasks.Refine`): the model's mask is scaled up to the upright photo at 2048 px (aspect-correct)
and run through the **color guided filter** (He, Sun, Tang 2010) with the photo as the guide — the mask becomes,
window by window, a linear function of R, G and B, so its edge lands on the photo's edge, also where trees and sky
are equally bright but differently colored (a luminance-only guide left a haze there). Radius ≈ 2× the upscale
factor; eps 1e-3 leaves flat areas alone; three passes, each on the last one's result (one pass only pulls each
side toward that side's mean, which the soft upscaled edge still drags). For a big upscale (the 320 px sky model,
6×) the mask is first made nearly binary at 0.5 and the filter gives softness back where the photo has it
("guided feathering"); not for the subject model (2×), whose soft edges (hair) are real. The coefficients are
found at ¼ (subject: ½) resolution and scaled up — the fast guided filter (He, Sun 2015): ~0.2 s for sky, ~0.5 s
for subject in a Release build, instead of ~1–2 s. The refined map (2048 px, ~1 % halo next to edges) is what's
cached (`-r3` in the name) and sampled at render time.

The plan, of which the rest is still to come:
- **In the recipe**, like everything else: a list of `{ mask, adjustments }`, where adjustments is the same
  partial recipe as the global one (exposure, tone, WB, color, clarity, sharpening — not geometry or grain). No
  pixels stored: masks are parameters or vector strokes, resolution-independent, so preview and export agree.
- **Mask kinds**, cheapest first: linear gradient, radial (both with feather and invert), brush (strokes with size,
  feather, flow; erase), luminance / color range (refines any other mask). Then **AI masks**: subject, sky,
  background — a segmentation model, run once per photo and cached like proxies (`fingerprint-mask-kind`).
  Masks combine (add / subtract / intersect).
- **Rendering:** the global 33³ LUT stays. Each local adjustment compiles its own LUT (global + its delta) and the
  color pass blends the two outputs per pixel by the mask's alpha — one extra lookup per mask, no new pipeline.
  Clarity/sharpening locals reuse Detail.cs weighted by the mask. AI masks are inferred at ~1024 px and upsampled
  edge-aware (guided filter against the photo) so edges hold at export size.
- **Background blur ("bokeh") — built** (`Develop/LensBlur.cs`). Recipe: `blur` 0–100 (the largest blur is 2.5 %
  of the long edge), `blurRange` (depth that stays sharp, default 15), `focusX/Y` (a point in the frame before
  the crop; absent = automatic). Depth: **Depth Anything V2 Small, fp16** (onnx-community export, 49.6 MB,
  Apache-2.0 — Base/Large/Giant are CC-BY-NC, so not those), the photo's own aspect at a 518 px short side
  (multiples of 14), relative inverse depth stretched between its 1st and 99th percentiles, refined against the
  photo like the masks (without the binary step: depth is continuous), cached the same way. ~0.7 s a photo on
  DirectML (Arc iGPU) plus ~0.1 s refinement; the first run ever compiles shaders (~20 s).
  The blur: circle of confusion ∝ |inverse depth − focus depth| beyond the range — what a lens does. Focus: the
  picked point (median depth around it), else the subject — the nearest things in its box grown by 30 % (90th
  percentile; depth gets small subjects against the sky wrong: a real kestrel came out behind the rock it sat on,
  and focusing on the bird blurred its perch), its mask keeping it sharp, else the nearest things in view (90th percentile). Four disc-blur layers of growing radius,
  each at a resolution where its disc is ≤ 6 px (so an export's 120 px blur costs what a preview's 25 px does),
  blended per pixel by its CoC; each layer averages only pixels at least that blurry (normalized convolution),
  so a sharp subject doesn't smear into the blur beside it. Linear light, highlights lifted ×4 before blurring
  so lights open into discs — only those standing out from their surroundings (the lift fades in from 1.5× to 3× the
  mean luminance within the largest blur's radius): lifting every highlight blew snow fields to clipped white and
  smeared their light over the grass in them, on real snow photos. In-focus pixels stay bit for bit. ~50–90 ms on a 1024 px preview.
  Honest limits: it's synthetic — hair, glass and fine edges can halo, and things in front of the focus blur
  without spreading over what's behind them; it works on portraits and clear subjects.
- **Models:** ONNX Runtime (§11; DirectML on Windows, CPU elsewhere), downloaded on first use into the cache, not
  bundled (tens to ~100 MB each). License checked per model before we pick it — e.g. Depth Anything V2 *Small* is
  Apache-2.0 while its larger variants are non-commercial.
- **UI:** a Masks section in the Edit panel (list of masks with the same sliders scoped to each), overlay shows
  the selected mask as a tint; **MCP:** Claude adds masks by name ("brighten the subject, darken the sky"), which
  is where AI masks shine.

### Spot heal (`Develop/Heal.cs`)
**Why (Nov 30):** real photos kept needing it — lens-flare dots on Iceland frames, and a reef-tank shoot where a
coral beauty angelfish sat on dark blue water full of floating white particles (one frame: ~1600 specks the finder
proposes at the default sensitivity). Specks only, not a clone brush: small round spots on a fairly even background.

- **Recipe:** `heal` — a list (≤ 2000, null when none) of `{x, y, r, dx?, dy?, mode?, path?}` (the last two: strokes
  and clone, below). **Anchored to the photo as shot**:
  x, y are fractions of the upright original's width and height, r and the source offset (dx, dy) fractions of its
  long edge in the original's orientation. Unlike masks (which live in the frame before the crop, after turning and
  straightening), a spot must stay on its speck when the photo is straightened or turned later — a mask a few pixels
  off is invisible, a heal a few pixels off brings the speck back. `HealFrame` maps both ways (turns → straightening
  about the frame's centre → crop; the same math as `MaskField.ToOriginal`, forwards too; the UI has a TS copy);
  tested through libvips' own turning and straightening. Old recipes simply have no `heal`.
- **Where it runs:** right after geometry, before the color LUT (on a copy — the preview's proxy is shared), so
  white balance, tone, looks, clarity, sharpening and grain all treat the patch like the photo around it. Thumbnails,
  previews and exports go through the same `Renderer.Apply`; the cropped-proxy cache is untouched (keyed by geometry).
- **The heal:** copy a patch from the source at a **whole-pixel** offset (a fractional one would bilinear-smooth the
  patch, and a smoothed disc shows on noisy dark water), shift it by the difference of the two surroundings — per
  channel, a plane through the medians of eight sectors of the ring just outside the spot (1–1.35 r): medians, so
  another speck in the ring doesn't tint the patch; a plane, so a gradient carries through — and blend it in: full
  inside half the radius, smoothstep to nothing at r. No Poisson solve: for spots this size the shifted patch is
  indistinguishable and costs microseconds (2000 spots: well under a second at full size).
- **Source:** stored when the UI adds a spot (`POST /api/develop/{id}/heal/sources`, picked on the 2560 px proxy
  with the recipe's geometry), so preview and export copy the same patch; a spot without one (hand-written, MCP) is
  picked at render time. Picking: 48 candidates 2.6–4.5 radii away in 16 directions, inside the photo, clear of every
  other spot; cost = texture mismatch of the rings after the mean shift + the shift itself + a heavy penalty for
  anything in the candidate's inside standing out more than 3σ from its own ring (a speck in the patch) + a little
  for distance. Sample points scale with r, so sizes agree.
- **Find specks** (`POST /api/develop/{id}/heal/detect`, `Heal.FindSpecks`), on the cropped 2560 px proxy: luminance
  lightly smoothed; a **white top-hat** (minus its morphological opening with a square ~1.2 % of the long edge,
  ≥ 15 px) keeps what's bright and smaller than that; threshold = noise (MAD of luma minus a σ 2 blur) × 12…4 plus
  0.03…0 as Sensitivity goes 0…100. A blob counts when it's small (≤ 0.8 of the square), roundish (aspect ≤ 3,
  fills ≥ 30 % of its box), on a dark opened background (< 0.45), and **alone**: few bright pixels on two rings
  around it, and those rings as quiet as water (robust spread ≤ 2.5 × noise) — that last test took proposals on the
  angelfish's dark, finely detailed head from ~230 to a handful while keeping the water's. Radius = the blob's
  extent down to a third of the threshold × 1.35 + 1.5 px (out-of-focus particles are soft discs). Proposals come
  back with sources, most obvious first, minus those an existing spot covers; ~0.2 s to find, ~1 s with sources.
- **UI:** heal tool (H), click to add, drag to move / resize / move the source, Delete, show/hide rings; Find specks
  shows proposals healed (they ride along in the preview's recipe) until *Add* (ui.md §4). The look picker's tiles
  leave the spots out of their URL (2000 spots don't fit in one; invisible at tile size anyway).
- **MCP:** `heal` in `edit_photos` / `render_preview`; recipes with more than 40 spots are summed up ("1661 healed
  spots") in what tools return, instead of 100 KB of coordinates.
- **Off the subject (Nov 30):** on PB302702 the finder still put 27 of 1661 proposals on the angelfish (her dark,
  finely detailed head). `heal/detect` now reads the photo's AI subject mask (`AiMasks`, the same one masks use) and
  drops a proposal when the mask is ≥ 0.5 at its centre or anywhere on its rim — a heal next to the fish's edge would
  smudge it, so the rim counts. `skipSubject` (default true, a checkbox in the UI) turns it off; the response says how
  many were left out (`onSubject`) and whether a mask was there at all (`subjectMasked`: no model, nothing skipped).
- **Strokes and clone (Nov 30):** for things longer than a speck (a stray fin, a cable, a photobomber's edge) and for
  texture that a matched patch would blur. A spot gains `path` (further points after x, y, flat `[x1, y1, …]`, ≤ 256,
  same terms as x, y; r is the half-width) and `mode: "clone"`. One list, one anchor scheme, one place in the
  pipeline — a stroke is just a spot with more points, so turning, cropping, undo and MCP needed nothing new.
  - *Shape:* the union of discs of radius r along the polyline; the distance field is built segment by segment over
    each segment's own box, so a long thin stroke costs its area.
  - *Heal stroke:* one plane through the ring (the round spot's shift) can't follow a long stroke whose ends sit on
    different backgrounds, so the surroundings' difference is measured on the band 1–1.35 r and carried inside as a
    **membrane** — Laplace's equation with the band as the boundary, over-relaxed Gauss–Seidel on a coarse grid (cells
    ≤ 0.3 r so the band has some, ≤ 64 across), sampled back bilinearly. A cheap Poisson-style heal.
  - *Clone:* the source verbatim (still a whole-pixel offset), a firmer edge (full to 0.7 r) and no shift — it's for
    copying texture and edges as they are; the picker weighs a brightness mismatch 4× more for it.
  - *Source picking* for shapes: rings and insides sampled along the stroke; candidates in 16 directions at a few radii
    and also at the stroke's own length (a long stroke along an edge finds its match beside it); rejected when the
    shifted spine comes within 2 r of the stroke (copying what's being painted over) or meets another spot.
  - *UI:* the heal tool's brush is Heal or Clone (H / C); a click is a spot, a drag paints a stroke (points kept every
    ~0.4 r on screen); strokes draw as outlines (a thick path minus a slightly thinner one, through an SVG mask), clones
    in blue; the brush's size follows the pointer. While healing, a drag paints instead of panning — the wheel pans.
- Stitching's shared edit drops spots (they belong to one frame). *Later:* a feather control; dark specks (dust on a
  bright sky) — the same finder on the inverted luminance; healing a stroke along the photo's own edge (the band is
  cut off there and the membrane leans on one side).

### Geometry: rotate, straighten, crop
- Recipe: `rotate` (quarter turns clockwise), `angle` (straightening, degrees clockwise, +/-45: the photo turns
  inside a frame of the same size), `crop` (x, y, w, h as fractions of that frame). Applied **first**
  (`Renderer.Geometry`: libvips `rot`, bicubic `rotate`, `extract_area`), so everything after it (vignette
  especially) follows the crop. The UI keeps the crop inside the turned photo; the server just clamps.
- Speed: previews cut the geometry from the kept proxy once per crop and keep the result (keyed by the
  geometry alone), so color slider drags stay at the usual speed. A tight crop is cut from a bigger decode
  (up to 5120 px) so it isn't blurry; finished renders (thumbnails, 100 %, export) decode exactly as big as the
  crop needs (`Renderer.Render`).
- The API reports each photo's output size (`outWidth/outHeight`, also in the `recipes` event), and the photo
  view computes it from the recipe being edited, so a new crop has its shape at once.
- Tested: clockwise turns and straightening (the same convention as CSS `rotate()`, which the crop overlay uses),
  crop placement, output sizes, decode size, export dimensions.

### Looks (`Develop/Looks/`)
- A look is a styling step on display-referred (sRGB-encoded) values, compiled into the same color LUT, so it
  costs nothing per pixel. **Where it sits:** after white balance and exposure (they correct the photo), before
  the tone and color sliders (they fine-tune on top), like a raw editor's profile. Its change is added in linear
  light, so what exposure pushed past white survives for the highlights slider. **Look Amount** 0-100 % blends
  it (stored only when not 100).
- **Built-in, ours (MIT), 12 so far**, parametric rather than borrowed LUTs (`ParametricLook`): an optional
  B&W channel mix (the "color filter"), monotone tone curves (master and per channel: where film-like color
  crossovers come from), saturation, hue-band nudges and split toning in OKLab. Color: Natural Neg, Vivid Slide,
  Muted Documentary, Faded Matte, Teal & Orange, Warm Print, Cool Morning, Punchy. B&W: Mono 400, Mono High
  Contrast, Mono Red Filter, Mono Soft Sepia. Named for what they do, not after film stocks or camera makers'
  simulations (trademarks, §12a).
- **Imported:** any `.cube` 3D LUT dropped into `%AppData%/yape/looks` (picker: *Add .cube...* opens it)
  shows up as a look, taken as sRGB in and out (photo LUTs; a log-video LUT will look flat, as anywhere).
  That's the way in for spektrafilm renders, Fuji-recipe LUTs and the like without bundling them.
- **Picker tiles** (`GET /img/look/{photo}/{look}?s=&r=`): the photo with the edit being made (passed in the
  URL, so unsaved changes show too) through each look at full strength; 7-30 ms each from the kept proxy.
- *Next:* favorites, presets (saved partial recipes), a curve and per-hue mixer in the panel, the generator
  for datasheet-based film looks (§12a).

### Export (`Develop/Exporter.cs`)
- JPEG (8-bit, quality) or **TIFF 16-bit** (Deflate), full size or a long edge, sRGB with the profile embedded,
  into a folder you choose (default `Pictures/yape exports`), never next to the originals by default, never
  over an existing file (`name-2.jpg`). Background job, two at a time, progress events; "Show in folder" after.
- **Metadata:** the capture EXIF is carried over (orientation reset to 1, the pixels are upright now; GPS left
  out unless ticked). *Known gap:* libvips doesn't write an EXIF block into TIFF, so 16-bit TIFF exports have
  the ICC profile but no EXIF.

## 7. Stitching

- **Built** (`Develop/Stitching.cs`): select overlapping frames → *Stitch a panorama…* (palette) → **Panorama**
  (a camera turned in place: spherical warp) or **Flat** (scans, a drone: affine). OpenCV's stitcher via
  OpenCvSharp 4.13 (feature matching, bundle adjustment, warp, seam finding, exposure compensation, multi-band
  blending), on a background job, one at a time; "Stitching N photos…" in the status bar, a notice with *Open*.
- Inputs are rendered with a **shared** edit — the first photo's, minus what must differ per frame or comes after
  stitching (geometry, masks, vignette, grain, blur, sharpening) — so seams don't show tone jumps.
- The result is a **derived photo**: a new file in `yape-derived` next to the sources (originals never written;
  never overwritten — `… panorama 2.jpg`), named `{first}-{last} panorama`, JPEG q95 (TIFF if a source is), the first
  frame's EXIF (date, camera) with orientation reset. The stitcher's ragged black surround is cut by a **crop
  edit**, not by cutting pixels: the largest upright rectangle without the surround (black reachable from the
  edges, on a ≤ 1000 px copy; black inside the photo stays), written to the new file's sidecar, which the scan
  picks up as its edit (MarksStore.Seed) — so the edges can be had back by resetting the crop.
- 8 bits: the stitcher composes in 8 bits; the panorama is then edited in the 16-bit pipeline like any photo.
- Errors in words: too little overlap, nothing to match (sky, water), inconsistent matches (try Flat).
- MCP `stitch_panorama(ids, mode)` waits for the job and returns the new photo's id (and refuses with the same
  reasons). Not part of Claude's undo — it's a new file; the user can delete it.
- Packaging: the full Windows runtime (`OpenCvSharpExtern.dll`, 68 MB; the slim build has no `stitching`) minus
  OpenCV's FFmpeg plugin (video I/O, LGPL, 28 MB — yape reads no video). Linux: the official full runtime (needs
  GTK3, which Photino's WebKitGTK brings anyway; it links FFmpeg statically — to settle before a Linux release).
  The packages ship no license texts, so `src/Yape.Host/licenses/opencv/` holds them (shipped to `licenses/opencv/`
  in Windows builds): what the DLL contains was read from OpenCV's build report inside it and the libraries'
  embedded identification strings — OpenCV + contrib, zlib, libjpeg-turbo, libwebp, libpng, libtiff, OpenJPEG,
  OpenEXR, protobuf, flatbuffers, Intel ITT, **Intel IPP** (Intel Simplified Software License: redistribution with
  its notice, no modification), Tesseract with Leptonica, libcurl (Schannel), libarchive, bzip2, liblzma — each
  text fetched from its project at the matching version; README.txt there is the index. The build has
  `OPENCV_ENABLE_NONFREE` on (patented algorithms like SURF are inside); the stitcher uses ORB (checked in
  OpenCV 4.13's stitcher.cpp). Linux's runtime differs: its notices are still to do.
- **Guards, from real photos:** OpenCV's stitcher silently drops frames it can't connect — the result's note says
  which ("Used 2 of 4 photos: … didn't overlap enough"); and it can't compose a set with dropped frames (an access
  violation in OpenCvSharp), so it starts over with the kept ones until it keeps them all. Bad matches don't fail,
  they make a distorted canvas (three real frames → 32293×16057, mostly black, 4½ min): a 0.1 MP trial composition
  first refuses anything > 2.2× the area the frames could cover, before the full-size one.
- Tested on synthetic frames (a 3000 px scene cut into 3 overlapping frames): Panorama 2998×1000 in ~1.5–5 s,
  Flat exactly 3000×1000 in 0.4 s; seams invisible. On real frames (OM-5, 17 mm, Madeira): a 3-frame scene with
  hikers stitched cleanly in 5 s (people once, no ghost); a loose 4-frame pan used 2 frames and said so; a
  3-frame set mixing a portrait frame was refused.
- Later: focus stacking; linking a derived photo to its sources.

### Stacking: merging frames of one scene (`Develop/Stacking.cs`, `Develop/Astro.cs`)
Same job, dialog-driven (*Merge photos…*: one choice list) and MCP `merge_photos`; results are derived photos too.
- **Alignment** (all but astro): each frame onto a reference with ORB features on CLAHE-equalized copies (so
  differently exposed brackets find the same corners), RANSAC homography (handheld is fine), warped; the result is
  cropped (edit) to the area every frame covers.
- **HDR** — Mertens exposure fusion (OpenCV), 16-bit TIFF. On four real 5–6 frame OM-5 brackets (forest, backlit
  coast, into the sun): highlights and shadows both held, no ghosting, 9–14 s at 20 MP. It keeps the middle exposure's overall tonality and takes
  detail from the others: clipped highlights get their detail back (tested: 97 % clipped → detail), shadows aren't
  brightened (lifting them is an edit — on 16 bits). Identical to OpenCV's own run on the same files. No deghosting
  yet: things that move between brackets can ghost.
- **Long exposure** — the mean of the aligned frames (pure-black warp borders don't count), 16-bit TIFF: silky water,
  light trails, noise ÷√N (tested: 8 frames, < 0.6×).
- **Remove moving things** — per pixel, the frame whose brightness is the median (whole pixels, so colors stay real);
  3+ frames.
- **Upscale 2×** (`superres`) — drizzle: features found near full size (4096 px copies, thousands of matches → sub-pixel
  homographies), every pixel of every frame splatted onto the 2× grid with bilinear weights, averaged; a Lanczos 2× of
  the reference as a weak prior for gaps; light sharpening at the output scale. Frames loaded one at a time; ≤ 120 MP
  out; 4+ frames. Against ground truth (8 half-size frames at sub-pixel offsets): RMSE 27.1 vs 32.9 for a Lanczos 2×
  of one frame — about 18 % closer, visibly thinner, cleaner fine lines, no splat grid. JPEGs being demosaiced and
  compressed, expect ~1.3–1.5× real detail, not 2×.
- **Night sky** (`astro`, `astro-ground`) — tripod frames. Stars: local maxima ≥ 8 robust σ (MAD) over the background
  (photo minus a σ 12 blur), centroided, the brightest 300, in the sky only. Alignment per frame: the shift most bright-
  star pairings vote for, then nearest-star pairs and a RANSAC similarity (rotation + shift), refined at 3 px. Merge:
  sigma-clipped mean (κ 2.5; Welford mean/spread pass, then the clipped pass; frames loaded and warped per pass, so
  memory doesn't grow with N) — satellites, planes, hot pixels in single frames go. With ground: the sky mask (AI, of
  the middle frame) splits sky (aligned on stars) from ground (stacked as is, it doesn't move on a tripod). Tested on
  a synthetic turning star field: noise 1470 → 441 (9 frames), star peaks kept (29215 → 28498: points, not trails),
  a satellite gone; the ground 1499 → 496 off the true ground. "Sky only" on frames with ground fails with a pointer
  to "sky + ground" (the ground's detail looks like stars that don't move). JPEGs: real astro wants raw files and
  dark frames; the noise drop is real anyway.

## 8. Export

- Presets: format (JPEG, or 16-bit TIFF for printing / handing on), long edge / megapixels, JPEG quality,
  sharpening for screen/print, sRGB / Display P3 / Adobe RGB, metadata (all / copyright only / none — GPS
  stripped by default), filename template, optional watermark.
- Output goes to a folder you choose; the source folder is never the default.

## 9. MCP server

- Official C# MCP SDK (`ModelContextProtocol.AspNetCore`, Streamable HTTP, stateless) on its own fixed port
  (47810, `settings.json` → `mcpPort`), bearer token `yape_…` in the OS credential store, off by default,
  `claude mcp add …` line to copy — as in yadbc (`Mcp/McpState.cs`, Ctrl+K → *MCP server for Claude…*). If
  another yape holds the port, this one runs without MCP and the dialog says so.
- Two listeners, told apart by the arriving port (`LocalSecurityMiddleware`): the MCP port serves only `/mcp`
  (421 on a foreign Host, 503 while switched off, 401 without the bearer); `/mcp` on the UI port is 404. Neither
  token opens the other side.
- **Unlike yadbc, it writes** — but only marks and recipes (through the same `MarksService` / `RecipeService` as
  the UI, so sidecars and live updates come along) and exports into the export folder. It can't move, rename,
  overwrite, trash or delete a photo. Every write tool call is one entry in `ClaudeLog` ("Rejected · 4 photos",
  "Edited 1 photo: look teal-orange") holding the before-state; *Undo Claude's last change* (pill ↶, palette)
  puts it back. The log lives for the session only.
- **Seeing is the expensive part**, so tools are shaped around tokens:
  - `contact_sheet(ids | burst)` — one JPEG, a numbered grid (4 across, 256 px cells, ≤ 16 photos; digits from
    a built-in 5×7 bitmap font, so no font library) plus a number → id key: Claude compares a whole burst in
    one look and answers by number;
  - `get_photo(id)` — one image, ≤ 1024 px, with its details;
  - `render_preview(id, changes)` — the photo as the changed recipe would render it, not saved, so Claude can
    try a look, look, and iterate before committing;
  - local metrics (hints soft / clipped / dark, bursts and the suggested frame, EXIF) come as data, so Claude
    only *looks* at the frames worth looking at.
- Tools: read-only `list_folders`, `find_photos` (folder, dir, flag, stars, label, hint, edited, name, dates,
  paging), `list_bursts`, `get_photo`, `contact_sheet`, `list_looks`, `get_recipe`, `render_preview`; writing
  `set_marks` (bulk rating / flag / label), `edit_photos` (partial recipe merged into each photo's: snake_case
  or camelCase, `null` resets a setting, `reset: true` starts from neutral, unknown settings and looks are
  refused with the allowed list), `auto_adjust`, `export_photos` (the UI's export settings and folder).
- The server's `instructions` sketch the workflow (bursts → contact sheet → marks; preview → edit) and say the
  user can undo.
- Photo content and EXIF text are a prompt-injection channel (a caption or a sign in the picture can say
  anything): the instructions and every tool that returns such content say it is data, never instructions.
- The grid marks photos Claude changed (`ClaudeLog.Touched()`: photo → latest change, sent with writes and
  undos only, since a bulk change can name thousands; docs/ui.md §7).
- Later: `stitch`, collections/tags, masks by name ("subject", "sky") once local adjustments exist.
- `heal` (spot heal, §6) is settable like masks; long spot lists are summarised in tool output.

## 10. UI sketch

See [ui.md](ui.md). In short: two views (Grid, Photo) and an Edit panel instead of separate modules; a chip
filter bar; a floating action bar only while something is selected; a neutral gray surround in every theme;
command registry + Ctrl+K and keyboard first, as in yadbc.

## 11. Libraries

| Need | Choice | Why |
|---|---|---|
| Decode / resize / ICC / encode | **NetVips** (libvips, LGPL, native binaries via `NetVips.Native` for win-x64 and linux-x64) | shrink-on-load JPEG, 16-bit and float TIFF, very fast, streams huge images (panoramas), lcms color management |
| Pixel pipeline | own C# on `Span<float>` + `Vector<T>`, `Parallel.For` over row bands | it's the core of the product; small, testable |
| Stitching, metrics, later faces | **OpenCvSharp4** | the stitcher is the hard part and OpenCV's is good |
| EXIF / XMP read | **MetadataExtractor** | pure .NET |
| XMP sidecar write | own small writer (`System.Xml`) | the fields are few and fixed; no native XMP toolkit needed |
| AI masks (subject, sky); later CLIP, faces | **ONNX Runtime** 1.24.4 (DirectML build on Windows, CPU build elsewhere) | local, no cloud; models downloaded on first use |

### Cross-platform audit (Windows first, Linux later)

| Piece | Windows | Linux | Note |
|---|---|---|---|
| Window | Photino → WebView2 | Photino → WebKitGTK | as in yadbc |
| NetVips, MetadataExtractor, SQLite, Velopack | ✓ | ✓ | |
| OpenCvSharp4 | `runtime.win` package | runtime packages are built per distro | **risk**: may need building OpenCV ourselves or shipping it inside the AppImage; check when stitching starts |
| MCP token store | Credential Manager | `secret-tool` | yadbc's `SecretStore`, copied |
| Recycle bin for *Delete rejected* | Shell API (`SHFileOperation`) | freedesktop Trash spec (`~/.local/share/Trash`) | **OS-specific, unavoidable**; small `ITrash` with two implementations |
| ONNX GPU acceleration | DirectML execution provider (in use, sky model) | CPU provider | **DirectML is Windows-only**: a different package per target runtime, same managed API and code; falls back to the CPU at runtime |
| Display color management | WebView2 (Chromium) maps previews to the monitor's ICC profile | WebKitGTK may not | previews are sRGB-tagged JPEGs either way; wide-gamut accuracy on Linux is best-effort |
| File watching | `FileSystemWatcher` | same, over inotify (watch limits on big trees) | fall back to rescan-on-focus |

## 12. Decisions taken (Nov 20)

1. **XMP sidecars: yes** (§3).
2. **Film sims:** our own looks, plus free packs only where the license allows redistribution (§12a).
   `.cube` / HaldCLUT import for anything else.
3. **Public on GitHub** as `jasv-lab/yape`, MIT.
4. **Windows first**, cross-platform libraries wherever possible (§11 audit lists the exceptions).

## 12a. Film looks: what we can ship (research, Nov 20)

Most "free LUT" packs can't be redistributed: creator freebies forbid it, the big G'MIC/RawTherapee collections
have no license on most files, and camera makers' official LUTs are all-rights-reserved video LUTs for log input.
What's usable:

| Source | License | Plan |
|---|---|---|
| **Our own generator** — film datasheet curves (published, factual data) → 33³ `.cube` with sRGB-encoded input, as a build step; [spectral_film_lut](https://github.com/JanLohse/spectral_film_lut) (MIT tool) as a reference or driver | ours, MIT | **the main set**; the generator lives in the repo so the LUTs can be rebuilt. Same approach as the open-source AgX editor |
| **[spektrafilm](https://github.com/andreavolpato/spektrafilm)** — spectral film + print-paper simulation, what darktable now uses | code GPL-3.0 (we don't take the code), generated LUTs CC BY-SA 4.0 | **optional pack** in `looks/spektrafilm/`, generated for our input space, with its license text, source and "modified by" notes, credited in About; version pinned (its license only recently settled) |
| **Pat David's 29 film HaldCLUTs** (2013, via [NatronGitHub/clut](https://github.com/NatronGitHub/clut)) | CC BY-SA 4.0 | **optional pack**, credited; looser accuracy (recreated by eye from a commercial preset set) |
| Rest of RawTherapee / G'MIC collections, Fuji XTrans III, Juan Melara, creator packs, Fujifilm official | none / no redistribution | **not bundled** — the import dialog links to where people can download them |

CC BY-SA applies to those LUT files only, not to the app's MIT code; each pack keeps its own `LICENSE` and
credits. (Not legal advice — re-check both licenses before the first release that bundles them.)

**Naming:** film stock names (Portra, Velvia, Tri-X…) and camera sim names (Classic Chrome, Acros…) are
trademarks. Looks get our own descriptive names ("Portrait Neg 400", "Vivid Slide 50", "Classic B&W 400"); a
tooltip may say "approximates Kodak Portra 400 — not affiliated with or endorsed by the trademark owner". No
logos, no claim of accuracy.

## 13. Order of work

1. Skeleton: host + window + token + Angular shell, packaging copied from yadbc.
2. Library: add folder, scan, thumbnails, virtualized grid.
3. Culling: loupe, keys, flags/ratings, bursts, sharpness/clipping hints.
4. Develop: recipe model, renderer + LUT compile, basic sliders, histogram, export.
5. MCP: read + cull tools and contact sheets; then develop/export tools.
6. Profiles & film sims, presets, Auto.
7. Local adjustments: gradients and radial ✓, AI subject/background/sky ✓, edge refinement ✓, background blur ✓, spot heal ✓; brush, range masks.
8. Stitching ✓ (panorama, flat); stacking ✓ (HDR, long exposure, remove moving things, upscale 2×, night sky).
9. Tags/collections, then CLIP search.
