# yape — UI and interaction design (draft v0)

Simplicity is the brief: few screens, one panel at a time, nothing that's only on a toolbar, keyboard first,
the photo as large as possible. Patterns come from a look at editors on Mobbin (VSCO, Google Photos, Halide,
Canva, Adobe Express, Telegram, Air, Cosmos, Visual Electric — Lightroom, Capture One and dedicated culling
apps aren't on Mobbin, so culling is designed from first principles). Reference screens are listed at the end.

## 1. Principles

- **Two views and a panel**, not modules: **Grid** and **Photo** (Enter / Esc between them). Editing is the
  right-hand panel of the Photo view, not a separate "Develop" mode — you can flag, rate and edit without
  switching context.
- **The photo is the UI.** Chrome is thin, neutral gray and gets out of the way; the surround of a photo is always
  neutral (never tinted, never pure black or white), because surround color skews how you judge color and
  exposure. The accent color lives on controls only.
- **One command registry** (from yadbc): every action has an id, label, shortcut and `when` check, and the
  palette, context menus, the few visible buttons and tooltips all render from it. Nothing is reachable only
  from one place. The MCP tools sit on the same services.
- **Actions appear when they apply.** Batch actions show in a floating bar only while something is selected;
  edit sections show values only when changed; a look's Amount slider exists only while a look is applied.
- **Never lose work, never block.** Every change is undoable (Ctrl+Z, including Claude's), there are no Save
  buttons, and background jobs (thumbnails, metrics, stitching, export) report in the status bar, never modally.

## 2. Layout

```
┌──────────────────────────────────────────────────────────────────────────────┐
│ ‹ Trips / 2026 Iceland        [ Search or command…  Ctrl+K ]    Claude ● 12 ↶ │  top bar 40px
├────────┬─────────────────────────────────────────────────────────────────────┤
│ Folders│ ⚑ Picked ▾  ★≥3 ▾  #tag ▾  Edited ▾  Date ▾   Save filter   ▭▭ ─●─  │  chip bar
│  …     │ ┌────┐┌────┐┌────┐┌────┐┌────┐┌────┐                              │
│Collect.│ │    ││ 3  ││    ││    ││    ││    │   grid (virtualized,          │
│  …     │ └────┘└────┘└────┘└────┘└────┘└────┘   stacks show a count)        │
│Smart   │ ┌────┐┌────┐ …                                                     │
│  …     │                                                                       │
│        │          ╭── 4 selected · Tag · Stitch · Export · Compare ── ✕ ──╮   │  only with a selection
├────────┴─────────────────────────────────────────────────────────────────────┤
│ 812 photos · 34 picked · 120 rejected      thumbnails 640/812 ▕███░▏   ⓘ     │  status bar 24px
└──────────────────────────────────────────────────────────────────────────────┘
```

- **Sidebar** (Ctrl+B toggles): Folders, Collections, Smart filters. Narrow, collapses entirely.
- **Chip bar** above the grid (Air's pattern): Flag, Stars, Label, Tag, Edited, Date, Camera; each chip opens a
  small popover; active chips show their value with ×. **Save filter** turns the current chips into a smart
  filter. Thumbnail size slider at the right. No filter sidebar.
- **Grid:** our own virtualized grid (like yadbc's results grid), square cells; Ctrl+scroll (or a trackpad
  pinch) and the slider change their size, keeping the photo under the cursor in place; the photo letterboxed on neutral
  gray. Overlays only on hover or when set: stars, flag, color label dot, stack count, quality badge (soft /
  clipped), edited mark, "Claude touched this" dot that fades after a while.

### Photo view

```
┌──────────────────────────────────────────────────────────────────────────────┐
│ ‹ Grid   IMG_4182.jpg  ★★★★☆ ⚑            [ Ctrl+K ]          Info  Edit    │
├────────────────────────────────────────────────────────────┬─────────────────┤
│                                                            │ Auto            │
│                                                            │ Look            │
│                      the photo                             │  ▢▢▢▢ Amount 70 │
│                                                            │ ▾ Light       ↺ │
│                                                            │   Exposure +0.3 │
│                                                            │   Contrast   ─  │
│                                                            │ ▸ Color         │
│                                                            │ ▸ Detail        │
│                                                            │ ▸ Effects       │
│                                                            │ ▸ Crop          │
│                                                            │ histogram       │
├────────────────────────────────────────────────────────────┴─────────────────┤
│ ▢ ▢ ▢ ▣ ▢ ▢ ▢ ▢ ▢ ▢ ▢   filmstrip (F toggles)                                │
└──────────────────────────────────────────────────────────────────────────────┘
```

- Right panel has two tabs, **Info** (EXIF, tags, collections, history) and **Edit**; Tab hides the panel
  entirely for a clean view. Culling only needs the photo, so the panel starts hidden until you open Edit (E).
- **Compare** (C): two photos side by side, zoom/pan locked together; arrows change the right-hand candidate, the
  left one is the "select". **Survey** (N): the selection tiled to fit, flagging removes a tile.

## 3. Culling

- **Keys** (single letters, no modifiers; they act on the grid's selection — or the photo in focus — in the
  grid, on the one photo in the photo view, on the focused tile in a survey):

  | Key | Action |
  |---|---|
  | ← → (↑ ↓ in grid) | move |
  | P / X / U | pick / reject / unflag |
  | Shift+P / Shift+X | flag and stay (no auto-advance) |
  | 0–5 | stars (0 clears) |
  | 6–9 | color label red / yellow / green / blue; the same key again clears it (purple: palette) |
  | Ctrl+Z / Ctrl+Y | undo / redo a mark |
  | Enter / Esc | open (photo view, or survey for a collapsed burst) / one step back |
  | Alt+← / Alt+→, mouse back / forward | back / forward between the grid, a survey and a photo, like pages |
  | Space or click | photo view: 100 % at that spot, or back to fit (animated) |
  | Ctrl+scroll / pinch | photo view: smooth zoom around the cursor, fit to 800 %; scroll and drag pan |
  | Ctrl+0 / Ctrl+1 / Ctrl+= / Ctrl+- | photo view: fit / 100 % / zoom in / out (Esc also goes back to fit) |
  | N | survey the selection side by side |
  | S | expand / collapse the burst in focus |
  | F | full screen: just the photo with its edit; ←/→, marks and B work there; Esc, F or a click leave |
  | Shift+F | photo view: filmstrip on/off |

- **Auto-advance** after a flag or rating of one photo, on by default; toggled in the status bar or palette.
- **Bursts** show as one cover with a count badge: the suggested frame (sharpest without blown highlights).
  S expands the burst in place; **Enter on a collapsed burst opens a survey of its frames** with the suggestion
  in focus — mark them there (P on the keeper, X on the rest), Enter one to see it large.
- **History:** opening a photo or a survey is a history entry, so back / forward (keys, mouse buttons) walk
  grid ⇄ survey ⇄ photo; Esc is the same as back. Back from a photo opened in a survey returns to that tile;
  back to the grid lands on the photo you were looking at.
- **Survey** (N, or a burst): the photos tiled as large as they fit. Rejected tiles dim but stay, so an undo
  doesn't reshuffle them. (A separate 2-up Compare with locked zoom is left for later; survey covers it.)
- **Photo view:** zoom is continuous (a pill shows the percentage; click it for fit); the full-resolution image
  loads only once the zoom shows more pixels than the base image has. The 1600 px thumbnail at once, the full file for 100 % (TIFFs rendered once to a full-size
  JPEG and cached), neighbours preloaded; header with name and EXIF, marks and hints; filmstrip below. The
  survey's header shows the same for the tile in focus. A file without EXIF (exports and edits from other
  tools often have none) says so instead of showing a blank.
- **Quality hints** are small badges (soft, clipped, dark; eyes closed later) and the Hints chip — they never
  flag anything on their own. **While any filter is on, bursts don't collapse**: the "soft" filter is there to
  find every soft frame, not one per burst.
- Reject is a flag, not a delete. Rejected photos dim; *Delete rejected…* (palette) moves the rejected photos
  of the current view to the Recycle Bin after a confirmation with the count.
- Status bar: photo count, how many shown / selected / picked / rejected, scan / analysis / thumbnail
  progress, the auto-advance toggle.

**Czech keyboard:** the digit row types `+ěščřžýáíé` without Shift. Digit shortcuts match on the physical key
(`KeyboardEvent.code` = `Digit3`), letters on the typed character (`key` = `p`), so both work on QWERTY and
QWERTZ. As in yadbc: **no Ctrl+Alt shortcuts** (that's AltGr on Czech) and no keys that need AltGr — which rules
out Lightroom's `\` for before/after.

## 4. Edit panel

- **E** opens the Edit panel on the right of the photo view (from the grid it opens the focused photo with the
  panel). Top to bottom: **histogram** (RGB screen-blended over luminance, clipping ticks at the ends), **Auto**
  (Shift+A) and **Reset**, then the sections in the order you'd work: **Light** (Exposure, Contrast,
  Highlights, Shadows, Whites, Blacks), **Color** (Temperature, Tint, Vibrance, Saturation), **Detail**
  (Clarity, Sharpening), **Effects** (Vignette, Grain, Background blur). Sections collapse (remembered); a section's reset shows
  only when something in it moved. Crop, curve and per-hue mixer: next.
- **Look** (between Auto/Reset and Light): tabs All / Color / B&W / Imported, a 3-column grid of live tiles of
  this photo through each look with the rest of the edit applied (re-rendered when the edit settles, not on
  every slider step). **Hover** tries a look on the big photo; **click** picks it (one undo step) and shows its
  **Amount** slider (double-click resets to 100). The section header names the current look; its reset removes
  it. *Add .cube...* opens the folder for your own LUTs.
- **Sliders** (Visual Electric / Telegram): label left, value right, accent-colored once moved; bipolar ones
  fill from the center; Temperature, Tint and Saturation show their colors on the track. Double-click resets;
  click the value to type one; arrow keys step a focused slider (the photo view leaves arrows to it).
- **Live preview:** the stage shows the backend's render as you drag (half size while dragging, full when you
  let go, the newest position always wins). Saved a moment after the last change. Each drag is one undo step
  (Ctrl+Z / Ctrl+Y: one history together with the culling marks).
- **Before/after:** hold **B** for the original (an "Original" pill shows). A split view is for later.
- **Copy / paste edits:** Ctrl+Shift+C copies the photo's whole recipe; Ctrl+Shift+V pastes it onto the grid's
  selection (or the photo in front), replacing theirs, as one undo step. (In dev mode with dev tools on,
  Ctrl+Shift+C is the inspector's; the shipped window has no dev tools.)
- **Masks** (last section; local adjustments): **M** adds a gradient (from the top edge to the middle, for a
  sky), **Shift+M** a radial (a circle in the middle, round on screen whatever the photo's shape); the + buttons
  in the section header do the same. A new mask is selected: its handles show on the photo and its sliders
  (Feather for a radial, then the Light and Color sliders, added to the global ones inside the mask) under the
  list. On the photo:
  - radial — drag the middle to move, the dot on its side and the one below to size it (Shift: round), the dot
    on the stick above to turn it (Shift: 15° steps); the dashed inner ellipse is where the feather starts;
  - gradient — full effect from the solid line, none past the dashed one; drag either line's dot, or the
    middle dot to move both.
  While you drag, a **red tint** shows where the mask works and how strongly; the eye on the selected row keeps
  it on. **Invert** turns it inside out (darken everything but a subject). Rows show what a mask does
  ("Exposure −0.6"); the trash removes one. **Esc** puts the mask down (handles go away) before anything else.
  Each drag, slider or toggle is one undo step.
- **Merge photos…** (palette, with 2+ frames of one scene selected): a choice list — **HDR** (brackets), **Long
  exposure** (silky water, less noise; 10+ frames), **Remove moving things** (3+), **Upscale 2×** (a handheld burst,
  4+, 8+ better), **Night sky…** (asks whether there's ground; with ground it makes the sky mask first, asking for the
  model once). Runs in the background like stitching; the notice opens the new photo.
- **HDR slider** (Light): HDR from this one photo — bright areas down, dark areas up, detail kept.
- **Stitch a panorama…** (palette, with 2+ photos selected): asks *Panorama* (turned in place) or *Flat* (scans,
  a drone), then works in the background ("Stitching N photos…" in the status bar); a notice with **Open** shows
  the result — a new photo in `yape-derived` next to the frames, already cropped to straight edges (a crop edit).
  If the photos don't fit together, the notice says why.
- **Background blur** (Effects): a shallow depth of field from a depth model. The first time on a photo it finds
  the depth (the model is downloaded once, after asking); then **Focus range** (how much depth stays sharp) and
  **Focus**: automatic (on the subject — its mask, if the subject model is there, keeps it sharp) or **Pick**, then
  click the photo where it should be sharp (crosshair cursor; Esc cancels). *Auto* goes back to automatic.
- **AI masks** (the ✦ button in the Masks header): **Subject**, **Background** (the subject inverted) or **Sky**,
  found in the photo itself. The first time, yape asks before downloading the model (size, source, license;
  progress in the status bar); after that, a photo's mask takes a moment once ("Finding the subject…": ~2 s with a GPU,
  10–15 s on a CPU) and is instant afterwards. No handles: picking one flashes its red tint for a moment (the eye keeps it on); Invert
  and the sliders work as for the others. Brush and range masks: next.
- **Heal & clone** (section after Masks): **H** (or *Heal tool*) turns the heal tool on — crosshair cursor; a click on
  the photo heals a spot there at the last size used. The picked spot is ringed in the accent color with a dot on its
  edge (drag to resize; **[** / **]** too, or set the next spot's size with none picked) and a dashed circle joined to
  it: where the patch is copied from (picked automatically; drag it to choose another). Drag a ring to move it,
  **Delete** removes the picked spot, **Esc** puts it down, then leaves the tool. The eye hides the rings (the heals
  stay). **Find specks** proposes the small bright blobs on a dark background (aquarium particles, dust against a
  night sky), ringed in yellow and shown healed; **Sensitivity** looks again; **Add** keeps them (one undo step),
  **Cancel** drops them; **Skip the subject** (on by default) leaves the AI subject alone and says how many it left
  out. The tool's **Brush** is **Heal** or **Clone** (**C** turns the tool on with Clone): a click makes a spot, a
  drag paints a stroke over something longer (outlined; clones in blue); a clone copies its source as it is, for
  texture and edges. The brush's size is drawn at the pointer. Zoom still works (Space, Ctrl+scroll); while the tool
  is on, a drag paints, so pan with the wheel.
- **Edited** photos carry a small sliders pill in the grid, and their thumbnails show the edit.

## 5. Crop

- **R** (or *Crop* in the Edit panel; from the grid it opens the photo) switches the stage to crop mode: the
  whole frame with the crop box over it and the rest dimmed, rule-of-thirds lines in the box (a finer grid while
  straightening). Drag the box to move it, its corners / edges to resize; the box can't leave the turned photo:
  a drag past the edge stops at it instead of jumping.
- The bar under the photo (Telegram's layout): aspect pills **Free, Original, 1:1, 4:5, 3:2, 16:9** (a locked
  aspect keeps only the corner handles; the crop keeps its portrait / landscape orientation), **swap** (X),
  **rotate left / right**, a **Straighten** slider (+/-45 deg, 0.1 deg steps, double-click for 0) with its value,
  Reset, Cancel, **Done**. Straightening keeps a crop you haven't drawn as the largest that fits (the photo
  zooms in as you tilt it); one you drew shrinks about its center only as far as it must.
- **Enter** applies (one undo step), **Esc** cancels; while cropping, other keys (marks, browsing) wait.
- *Later:* auto-level (detect the horizon), flip, a dial instead of the slider, crop presets.

## 6. Export

- **Ctrl+Shift+E** (the selection, or the photo in front) opens a small dialog: format (JPEG / TIFF 16-bit
  as pills), quality (JPEG), size (full, 3840, 2560, 2048, 1080), metadata (keep EXIF; include GPS, off by
  default), folder with *Change...*. The choices are remembered; **Ctrl+E** exports again with them, no dialog.
  Progress in the status bar; a notice with *Show in folder* when done. Presets, filename templates and a
  watermark: later.

## 7. Claude (MCP) in the UI

- Ctrl+K → *MCP server for Claude…*: on/off, the `claude mcp add …` line (token masked until you reveal it,
  copy button), *New token*, and a note on what Claude can and can't do.
- A **Claude pill** at the right of the top bar appears once Claude has called a tool (and stays while it made
  changes, or for 15 minutes after its last call): a dot that pulses while tool calls come in, the number of
  changes this session, and ↶ to undo the latest. Clicking it lists the changes, newest first ("4 stars,
  picked · 1 photo"), with *Undo the latest*. The palette has *Undo Claude's last change* too. Claude's changes
  are separate from your Ctrl+Z history.
- What Claude changes shows up live in the grid (the same marks / recipes events as your own edits), and the
  photos it changed carry a small **sparkle mark** (top right, before the color label: a shape, so it can't pass
  for the blue label). It flashes with a halo once when the change arrives, then stays for the session; a
  collapsed burst's cover carries it when Claude changed any of its frames. The tooltip names the change; undoing
  it takes the mark away (or back to Claude's previous change to that photo).
- When Claude renders previews or contact sheets, nothing pops up in the window; you only see committed changes.

## 8. Look and feel

- **Dark by default** with exactly neutral grays (R = G = B, no blue tint); a light theme lightens the chrome —
  the canvas around a photo stays a neutral gray in both (dark gray / mid gray). Tokens in `web/src/styles.css`.
- Inter for UI, tabular figures for values; 13 px base; 4 px radius; lucide icons (as in yadbc).
- Motion only for orientation (panel slide, grid ↔ photo zoom from the thumbnail), ≤150 ms, off with
  `prefers-reduced-motion`.
- Tooltips after 400 ms with the shortcut from the registry ("Pick · P").
- **Tags are pills** (Material 3 chips, flattened): fully rounded, one flat fill, no border — *suggested* in
  the accent, hints (*soft*, *clipped*, *dark*) amber, pick / reject as small round icon pills, stars and a
  burst's count on a dark scrim over photos, tonal in headers. Classes `pill`, `pill-sm`, `pill-icon`,
  `pill-accent` / `-warn` / `-reject` / `-pick` / `-tonal` in `web/src/styles.css`.

## 9. Keyboard map (globals)

| Action | Key |
|---|---|
| Command palette / search | Ctrl+K |
| Toggle sidebar / panel / filmstrip | Ctrl+B / Tab / F |
| Edit panel / Info panel | E / I |
| Crop | R |
| Heal tool (then [ / ] size, Delete removes) | H |
| Before (hold) / split | B / Shift+B |
| Clipping overlay | J |
| Copy / paste edits | Ctrl+Shift+C / Ctrl+Shift+V |
| Export… / export again | Ctrl+Shift+E / Ctrl+E |
| Undo / redo | Ctrl+Z / Ctrl+Y |
| Zoom fit / 100 % | Ctrl+0 / Ctrl+1 |

No browser-reserved keys (Ctrl+W/T/N/Tab, Ctrl+Shift+J/I/C outside the editor's own handler) — the window is
Photino, but staying off them keeps `YAPE_HEADLESS` debugging in a browser workable.

## 10. References (Mobbin)

- Filter chips + saved searches — Air: https://mobbin.com/screens/746740ff-0fe1-4ec3-bcb3-350951c7c424
- Selection-only action bar — Cosmos: https://mobbin.com/screens/ca5fc71d-56ce-4486-934a-586bbbefa500
- Collapsible slider sections with per-section reset — Visual Electric: https://mobbin.com/screens/29d6ce22-b621-499f-abf7-757955a18a2c
- Auto at the top, center-filled sliders — Canva: https://mobbin.com/screens/49e77586-4ecb-4b2e-9496-7ae7ddcfab72
- Changed values highlighted — Telegram web: https://mobbin.com/screens/13087df5-e5d4-45cc-8d93-018664fa19d5
- Grouped sliders with colored tracks — Adobe Express: https://mobbin.com/screens/01ac3574-a26c-414b-bbfc-0de2172a6316
- Look thumbnails + strength — VSCO: https://mobbin.com/screens/e6aa14d1-453c-476f-9d84-a699915b04b0 · https://mobbin.com/screens/df9557ce-8461-4c68-a07f-823919f788ca
- Single amount slider under a filter — Google Photos: https://mobbin.com/screens/e6c1b745-80eb-4d5f-bd5b-166418ff8acb
- Crop with straighten dial — Telegram web: https://mobbin.com/screens/2d0c3414-06cf-4bf3-8f76-2fe6ad823e7e
- Minimal export — Recraft: https://mobbin.com/screens/2651be4e-6a5d-4aa7-be5f-ae456be8333c
