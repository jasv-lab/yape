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
- Local adjustments (brushes, masks, AI subject masks), healing/clone. Global edits first.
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

### Renderer (one implementation for preview and export)
- Decode with libvips → convert from the file's ICC profile (sRGB, Display P3, Adobe RGB) to **linear float in a
  wide working space** (linear Rec.2020). 8-bit sources band if you push them hard; working in float at least
  never compounds rounding between steps.
- **All per-pixel color operations compile into one 3D LUT** (65³, tetrahedral interpolation): WB, exposure,
  global tone, color, the profile LUT, and the output transform. The recipe changes → the LUT is rebuilt
  (milliseconds) → applying it is one lookup per pixel no matter how many sliders moved. Hue/saturation work is
  done in OKLCh, so saturating a color doesn't shift its hue.
- **Spatial operations** run on float buffers around the LUT: crop/rotate first; local tone (highlights/shadows
  with a guided-filter mask) and clarity before it; sharpening, vignette and grain after. Radii are defined
  relative to the image's size, so a half-size preview looks like the full-size export.
- **Preview** = the same renderer on a cached proxy sized to the viewport (≈2–4 MP), returned as a JPEG. While a
  slider is being dragged it renders at half that and refines when you let go; stale renders are cancelled
  (latest wins: `switchMap` on the client, a `CancellationToken` on the server). 100 % zoom renders only the
  visible tile at full resolution.
- **Why on the CPU, not WebGL:** MCP edits and exports happen without the window, so the renderer has to live in
  the backend anyway; one renderer means preview can't drift from export. If dragging turns out too slow, the LUT
  design gives a cheap escape: upload the backend-built LUT as a 3D texture and apply it in a WebGL2 shader —
  the color math still exists only once.
- **Auto:** exposure and white balance from the histogram/gray-world estimate, a gentle contrast curve; written into
  the recipe as ordinary values you can see and change.
- Histogram (RGB + luminance) and clipping overlay from the preview render.

## 7. Stitching

- Select overlapping frames → **Stitch panorama**: OpenCV's stitcher (feature matching, bundle adjustment,
  spherical/cylindrical warp, seam finding, multi-band blending), run on a background job with progress.
- Inputs are rendered with a *shared* recipe first (same WB/exposure), so seams don't show tone jumps.
- The result is a **derived photo** — a new file in a `yape-derived` folder next to the sources, linked to them —
  that you edit like any other.
- Later, same mechanism: exposure fusion (Mertens) for bracketed JPEGs, focus stacking.

## 8. Export

- Presets: format (JPEG, or 16-bit TIFF for printing / handing on), long edge / megapixels, JPEG quality,
  sharpening for screen/print, sRGB / Display P3 / Adobe RGB, metadata (all / copyright only / none — GPS
  stripped by default), filename template, optional watermark.
- Output goes to a folder you choose; the source folder is never the default.

## 9. MCP server

- Official C# MCP SDK (Streamable HTTP, stateless) on its own fixed port, bearer token in the OS store, off by
  default, `claude mcp add …` line to copy — as in yadbc.
- **Unlike yadbc, it writes** — but only to the catalog (ratings, flags, tags, collections, recipes) and to the
  export folder. It can't move, rename, overwrite or delete a photo. Every change it makes is a history entry
  tagged "Claude", grouped per tool call, and shows up live in the open window; *Undo Claude's last change* is one
  click.
- **Seeing is the expensive part**, so tools are shaped around tokens:
  - `contact_sheet(ids | burst | filter)` — one image, a numbered grid of up to ~16 thumbnails: Claude compares
    a whole burst in one look and answers by number;
  - `get_photo(id, size)` — a single image, capped (≈1024 px long edge);
  - `render_preview(id, recipe?)` — the photo as the recipe would render it, so Claude can try a look, look at
    the result and iterate before committing;
  - local metrics (sharpness, clipping, bursts, EXIF) come as data, so Claude only *looks* at the frames worth
    looking at.
- Tools (sketch): `list_folders`, `find_photos` (filters), `get_photo`, `contact_sheet`, `get_metadata`,
  `set_rating` / `set_flag` / `set_label` / `tag` (bulk), `list_bursts`, `list_profiles`, `apply_profile`,
  `adjust` (partial recipe), `render_preview`, `stitch`, `export`.
- Photo content and EXIF text are a prompt-injection channel (a caption or a sign in the picture can say
  anything): tool descriptions say returned content is data, never instructions.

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
| Later: CLIP, faces | **ONNX Runtime** | local, no cloud |

### Cross-platform audit (Windows first, Linux later)

| Piece | Windows | Linux | Note |
|---|---|---|---|
| Window | Photino → WebView2 | Photino → WebKitGTK | as in yadbc |
| NetVips, MetadataExtractor, SQLite, Velopack | ✓ | ✓ | |
| OpenCvSharp4 | `runtime.win` package | runtime packages are built per distro | **risk**: may need building OpenCV ourselves or shipping it inside the AppImage; check when stitching starts |
| MCP token store | Credential Manager | `secret-tool` | yadbc's `SecretStore`, copied |
| Recycle bin for *Delete rejected* | Shell API (`SHFileOperation`) | freedesktop Trash spec (`~/.local/share/Trash`) | **OS-specific, unavoidable**; small `ITrash` with two implementations |
| ONNX GPU acceleration | DirectML execution provider | CPU (or CUDA) provider | **DirectML is Windows-only**; the provider is a startup choice, the code is the same |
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
7. Stitching.
8. Tags/collections, then CLIP search.
