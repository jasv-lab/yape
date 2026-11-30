import { HttpClient, HttpResponse } from '@angular/common/http'
import { computed, DestroyRef, inject, Injectable, signal, untracked } from '@angular/core'
import { takeUntilDestroyed, toObservable } from '@angular/core/rxjs-interop'
import { auditTime, catchError, combineLatest, debounceTime, filter, map, of, Subject, switchMap } from 'rxjs'
import { AiModels } from '../core/ai-models'
import { Commands } from '../core/commands'
import { Undo } from '../core/undo'
import { Marks } from '../culling/marks'
import { errorText, Library } from '../library/library'
import { Notices } from '../ui/notices'

/** Develop/Recipe.cs: every slider 0 when untouched; absent = 0. */
export type Recipe = Partial<Record<SliderKey, number>> & {
  /** A look's id (Develop/Looks): built-in, or 'cube:<file>' for an imported LUT. */
  look?: string
  /** 0–100; absent = 100. */
  lookAmount?: number
  /** Quarter turns clockwise, 0–3. */
  rotate?: number
  /** Straightening, degrees clockwise. */
  angle?: number
  /** Fractions of the frame (after the turns and straightening). */
  crop?: Rect
  /** Local adjustments, in order (Develop/Recipe.cs Mask). */
  masks?: Mask[]
  /** Background blur: how much depth stays sharp, 0–100; absent = 15. */
  blurRange?: number
  /** The point focused on (fractions of the frame before the crop); absent = automatic (the subject). */
  focusX?: number
  focusY?: number
  /** Healed spots (Develop/Heal.cs), applied before any color work. */
  heal?: HealSpot[]
}

/**
 * A healed spot: centre as fractions of the photo as shot (upright, before turns, straightening and crop), radius and
 * source offset as fractions of its long edge — so it stays on its speck whatever the geometry does.
 */
export interface HealSpot {
  x: number
  y: number
  r: number
  /** Where the patch comes from, relative to the centre; absent = picked automatically. */
  dx?: number
  dy?: number
  /** Absent = heal (matched to its surroundings); 'clone' = the source copied as it is. */
  mode?: 'clone'
  /** A brush stroke's further points after (x, y), flat: [x1, y1, x2, y2, …]. */
  path?: number[]
}

/** The most points a stroke keeps (HealSpot.MaxPath). */
export const MAX_PATH = 256

/** The most spots a photo keeps (HealSpot.Max): a reef tank's water can hold a couple of thousand specks. */
export const MAX_SPOTS = 2000

const round5 = (v: number) => Math.round(v * 1e5) / 1e5

function cleanSpot(s: HealSpot): HealSpot {
  const out: HealSpot = { x: round5(s.x), y: round5(s.y), r: round5(s.r) }
  if (s.dx !== undefined && s.dy !== undefined && (s.dx || s.dy)) {
    out.dx = round5(s.dx)
    out.dy = round5(s.dy)
  }
  if (s.mode === 'clone') out.mode = 'clone'
  if (s.path && s.path.length >= 2) out.path = s.path.slice(0, MAX_PATH * 2).map(round5)
  return out
}

/** A spot's points (a stroke's, or just its centre), as [u, v] pairs of the photo as shot. */
export function spotPoints(s: HealSpot): [number, number][] {
  const pts: [number, number][] = [[s.x, s.y]]
  const p = s.path ?? []
  for (let i = 0; i + 1 < p.length; i += 2) pts.push([p[i], p[i + 1]])
  return pts
}

/**
 * Between the photo as shot (where heal spots live) and the photo box, which shows it turned, straightened and
 * cropped — Develop/Heal.cs HealFrame, in box px. Straightening turns the photo about the frame's centre.
 */
export class HealFrame {
  private readonly fw: number
  private readonly fh: number
  private readonly ox: number
  private readonly oy: number
  private readonly cos: number
  private readonly sin: number
  private readonly rotate: number

  constructor(r: Recipe, boxW: number, boxH: number) {
    const c = r.crop ?? { x: 0, y: 0, w: 1, h: 1 }
    this.fw = boxW / c.w
    this.fh = boxH / c.h
    this.ox = c.x * this.fw
    this.oy = c.y * this.fh
    const a = ((r.angle ?? 0) * Math.PI) / 180
    this.cos = Math.cos(a)
    this.sin = Math.sin(a)
    this.rotate = (((r.rotate ?? 0) % 4) + 4) % 4
  }

  /** Box px per unit of the photo's long edge. */
  get scale() {
    return Math.max(this.fw, this.fh)
  }

  toBox(u: number, v: number) {
    const [a, b] = [
      [u, v],
      [1 - v, u],
      [1 - u, 1 - v],
      [v, 1 - u],
    ][this.rotate]
    const ax = a * this.fw - this.fw / 2
    const by = b * this.fh - this.fh / 2
    return {
      x: this.fw / 2 + ax * this.cos - by * this.sin - this.ox,
      y: this.fh / 2 + ax * this.sin + by * this.cos - this.oy,
    }
  }

  fromBox(x: number, y: number) {
    const dx = x + this.ox - this.fw / 2
    const dy = y + this.oy - this.fh / 2
    const a = (this.fw / 2 + dx * this.cos + dy * this.sin) / this.fw
    const b = (this.fh / 2 - dx * this.sin + dy * this.cos) / this.fh
    const [u, v] = [
      [a, b],
      [b, 1 - a],
      [1 - a, 1 - b],
      [1 - b, a],
    ][this.rotate]
    return { u, v }
  }

  /** A vector in long-edge units → box px. */
  vecToBox(dx: number, dy: number) {
    const [a0, b0] = [
      [dx, dy],
      [-dy, dx],
      [-dx, -dy],
      [dy, -dx],
    ][this.rotate]
    const a = a0 * this.scale
    const b = b0 * this.scale
    return { x: a * this.cos - b * this.sin, y: a * this.sin + b * this.cos }
  }

  vecFromBox(x: number, y: number) {
    const a = (x * this.cos + y * this.sin) / this.scale
    const b = (-x * this.sin + y * this.cos) / this.scale
    const [dx, dy] = [
      [a, b],
      [b, -a],
      [-a, -b],
      [-b, a],
    ][this.rotate]
    return { dx, dy }
  }
}

/** The sliders a mask has (the Light and Color ones). */
export type MaskSliderKey = Extract<
  SliderKey,
  | 'exposure'
  | 'contrast'
  | 'highlights'
  | 'shadows'
  | 'whites'
  | 'blacks'
  | 'temp'
  | 'tint'
  | 'vibrance'
  | 'saturation'
>

/**
 * A local adjustment: where (a gradient or an ellipse, in fractions of the frame before the crop — the one
 * `crop` is in) and what (its sliders, added to the global ones there).
 */
export type Mask = Partial<Record<MaskSliderKey, number>> & {
  /** linear and radial are drawn by you; subject and sky by an AI model from the photo itself. */
  kind: 'linear' | 'radial' | 'subject' | 'sky'
  name?: string
  /** Linear: full effect on the (x1, y1) side, none from (x2, y2) on. */
  x1?: number
  y1?: number
  x2?: number
  y2?: number
  /** Radial: center, radii as fractions of the frame's width (rx) and height (ry), turn in degrees. */
  cx?: number
  cy?: number
  rx?: number
  ry?: number
  rotation?: number
  /** Radial: 0–100, absent = 50. */
  feather?: number
  invert?: boolean
}

const GEOMETRY_KEYS = ['x1', 'y1', 'x2', 'y2', 'cx', 'cy', 'rx', 'ry', 'rotation'] as const

export const isAiMask = (m: Mask) => m.kind === 'subject' || m.kind === 'sky'

function cleanMask(m: Mask): Mask {
  const ai = isAiMask(m)
  const out: Mask = { kind: ai || m.kind === 'linear' ? m.kind : 'radial' }
  if (m.name) out.name = m.name
  if (!ai)
    for (const k of GEOMETRY_KEYS) {
      const v = m[k]
      if (v) out[k] = Math.round(v * 1e4) / 1e4
    }
  if (out.kind === 'radial' && m.feather !== undefined && m.feather !== 50) out.feather = m.feather
  if (m.invert) out.invert = true
  for (const s of MASK_SLIDERS) if (m[s.key]) out[s.key] = m[s.key]
  return out
}

/**
 * The mask's strength (0–1) at a point, in px of the uncropped frame of fw×fh — Renderer.MaskField's math,
 * for drawing the mask over the photo while you place it.
 */
export function maskAlpha(m: Mask, x: number, y: number, fw: number, fh: number): number {
  const smooth = (t: number) => {
    t = Math.min(1, Math.max(0, t))
    return t * t * (3 - 2 * t)
  }
  let a: number
  if (m.kind === 'linear') {
    const x1 = (m.x1 ?? 0) * fw
    const y1 = (m.y1 ?? 0) * fh
    const dx = (m.x2 ?? 0) * fw - x1
    const dy = (m.y2 ?? 0) * fh - y1
    const len2 = Math.max(dx * dx + dy * dy, 1e-9)
    a = 1 - smooth(((x - x1) * dx + (y - y1) * dy) / len2)
  } else {
    const t = ((m.rotation ?? 0) * Math.PI) / 180
    const rx = Math.max((m.rx ?? 0.2) * fw, 0.5)
    const ry = Math.max((m.ry ?? 0.2) * fh, 0.5)
    const dx = x - (m.cx ?? 0.5) * fw
    const dy = y - (m.cy ?? 0.5) * fh
    const u = (dx * Math.cos(t) + dy * Math.sin(t)) / rx
    const v = (-dx * Math.sin(t) + dy * Math.cos(t)) / ry
    const r = Math.sqrt(u * u + v * v)
    const inner = 1 - Math.min(1, Math.max(0.02, (m.feather ?? 50) / 100))
    a = r <= inner ? 1 : 1 - smooth((r - inner) / (1 - inner))
  }
  return m.invert ? 1 - a : a
}

export interface Rect {
  x: number
  y: number
  w: number
  h: number
}

/** Crop mode's work in progress; applied as one undo step, or dropped. */
export interface CropDraft {
  rotate: number
  angle: number
  crop: Rect
  /** Not drawn by hand yet: straightening keeps it the largest crop that fits. */
  auto: boolean
}

const isFull = (c: Rect) => c.x < 1e-4 && c.y < 1e-4 && c.w > 0.9999 && c.h > 0.9999

/** The size an edit comes out at (Recipe.OutputSize on the backend): turned, then cropped. */
export function outputSize(w: number, h: number, r: Recipe | null): { w: number; h: number } {
  if (r?.rotate && r.rotate % 2) [w, h] = [h, w]
  if (r?.crop) [w, h] = [Math.max(1, Math.round(w * r.crop.w)), Math.max(1, Math.round(h * r.crop.h))]
  return { w, h }
}

/** The geometry part of a recipe, as the preview reports it ('rotate|angle|crop'). */
export const geometryKey = (r: Recipe) =>
  `${r.rotate ?? 0}|${r.angle || ''}|${r.crop ? [r.crop.x, r.crop.y, r.crop.w, r.crop.h].join(',') : ''}`

export interface LookInfo {
  id: string
  name: string
  group: 'Color' | 'B&W' | 'Imported'
  description: string | null
}

export type SliderKey =
  | 'exposure'
  | 'contrast'
  | 'highlights'
  | 'shadows'
  | 'whites'
  | 'blacks'
  | 'temp'
  | 'tint'
  | 'vibrance'
  | 'saturation'
  | 'clarity'
  | 'sharpening'
  | 'vignette'
  | 'grain'
  | 'blur'
  | 'hdr'

export interface SliderDef {
  key: SliderKey
  label: string
  min: number
  max: number
  step: number
  /** A colored track (temperature, tint, saturation). */
  track?: string
  /** Where double-click resets to, and what counts as untouched (0 unless said otherwise). */
  neutral?: number
}

export interface Section {
  id: string
  label: string
  sliders: SliderDef[]
}

const B = (key: SliderKey, label: string, track?: string): SliderDef => ({
  key,
  label,
  min: -100,
  max: 100,
  step: 1,
  track,
})

/** The edit panel's sections, in the order you'd work (docs/ui.md §4). */
export const SECTIONS: Section[] = [
  {
    id: 'light',
    label: 'Light',
    sliders: [
      { key: 'exposure', label: 'Exposure', min: -5, max: 5, step: 0.05 },
      B('contrast', 'Contrast'),
      B('highlights', 'Highlights'),
      B('shadows', 'Shadows'),
      B('whites', 'Whites'),
      B('blacks', 'Blacks'),
      { key: 'hdr', label: 'HDR', min: 0, max: 100, step: 1 },
    ],
  },
  {
    id: 'color',
    label: 'Color',
    sliders: [
      B('temp', 'Temperature', 'linear-gradient(90deg, #3c7bd9, #d8d8d8, #e0a030)'),
      B('tint', 'Tint', 'linear-gradient(90deg, #3fae4a, #d8d8d8, #c040b8)'),
      B('vibrance', 'Vibrance'),
      B('saturation', 'Saturation', 'linear-gradient(90deg, #888, #e0484d, #f5d90a, #46a758, #3e63dd)'),
    ],
  },
  {
    id: 'detail',
    label: 'Detail',
    sliders: [B('clarity', 'Clarity'), { key: 'sharpening', label: 'Sharpening', min: 0, max: 100, step: 1 }],
  },
  {
    id: 'effects',
    label: 'Effects',
    sliders: [
      B('vignette', 'Vignette'),
      { key: 'grain', label: 'Grain', min: 0, max: 100, step: 1 },
      { key: 'blur', label: 'Background blur', min: 0, max: 100, step: 1 },
    ],
  },
]

export const ALL_SLIDERS = SECTIONS.flatMap((s) => s.sliders)

/** A mask's sliders: Light and Color. */
export const MASK_SLIDERS = SECTIONS.filter((s) => s.id === 'light' || s.id === 'color').flatMap(
  (s) => s.sliders,
) as (SliderDef & { key: MaskSliderKey })[]
/** How much depth stays sharp around the focus (shown once Background blur is on). */
export const BLUR_RANGE: SliderDef = {
  key: 'blurRange' as SliderKey,
  label: 'Focus range',
  min: 0,
  max: 100,
  step: 1,
  neutral: 15,
}

/** How faint a speck "Find specks" still proposes. */
export const SENSITIVITY: SliderDef = {
  key: 'sensitivity' as SliderKey,
  label: 'Sensitivity',
  min: 0,
  max: 100,
  step: 1,
  neutral: 50,
}

export const FEATHER: SliderDef = {
  key: 'feather' as SliderKey,
  label: 'Feather',
  min: 0,
  max: 100,
  step: 1,
  neutral: 50,
}

/** Without the zeros: what's stored and compared. */
export const LOOK_AMOUNT: SliderDef = {
  key: 'lookAmount' as SliderKey,
  label: 'Amount',
  min: 0,
  max: 100,
  step: 1,
  neutral: 100,
}

export function clean(r: Recipe): Recipe {
  const out: Recipe = {}
  if (r.look) {
    out.look = r.look
    if (r.lookAmount !== undefined && r.lookAmount !== 100) out.lookAmount = r.lookAmount
  }
  if (r.rotate && r.rotate % 4) out.rotate = ((r.rotate % 4) + 4) % 4
  if (r.angle) out.angle = r.angle
  if (r.crop && !isFull(r.crop)) out.crop = r.crop
  for (const s of ALL_SLIDERS) if (r[s.key]) out[s.key] = r[s.key]
  if (r.masks?.length) out.masks = r.masks.map(cleanMask)
  if (r.heal?.length) out.heal = r.heal.slice(0, MAX_SPOTS).map(cleanSpot)
  if (r.blur) {
    if (r.blurRange !== undefined && r.blurRange !== 15) out.blurRange = r.blurRange
    if (r.focusX !== undefined && r.focusY !== undefined) {
      out.focusX = Math.round(r.focusX * 1e4) / 1e4
      out.focusY = Math.round(r.focusY * 1e4) / 1e4
    }
  }
  return out
}

export const same = (a: Recipe, b: Recipe) => JSON.stringify(clean(a)) === JSON.stringify(clean(b))

export interface Histogram {
  r: number[]
  g: number[]
  b: number[]
  l: number[]
}

export interface Preview {
  url: string
  histogram: Histogram | null
  photoId: number
  /** geometryKey of the recipe it was rendered with (crop mode waits for the uncropped one). */
  geometry: string
}

/**
 * The photo being edited (docs/ui.md §4): its recipe as you move sliders, a live preview rendered by the
 * backend (Develop/Renderer.cs) — at half size while a slider is being dragged, full size when it's let
 * go, stale requests cancelled — saved a moment after the last change, each change one undo step.
 */
@Injectable({ providedIn: 'root' })
export class Develop {
  private readonly http = inject(HttpClient)
  private readonly library = inject(Library)
  private readonly undo = inject(Undo)
  private readonly notices = inject(Notices)
  private readonly commands = inject(Commands)
  private readonly marks = inject(Marks)
  private readonly aiModels = inject(AiModels)

  /** The photo in the edit panel; null when the panel is closed. */
  readonly photoId = signal<number | null>(null)
  readonly recipe = signal<Recipe>({})
  /** Hovering a look in the picker: shown on the photo (not saved) until the pointer leaves. */
  readonly hoverLook = signal<string | null | undefined>(undefined)
  /** What the preview renders: the recipe, with a hovered look tried on. */
  private readonly previewRecipe = computed(() => {
    const hover = this.hoverLook()
    const draft = this.cropDraft()
    let r = this.recipe()
    this.aiRevision()
    if (hover !== undefined) r = { ...r, look: hover ?? undefined, lookAmount: undefined }
    // Crop mode shows the whole frame (turned, not straightened or cropped): the overlay does the rest.
    if (draft) r = { ...r, rotate: draft.rotate, angle: undefined, crop: undefined }
    // Found specks show healed while you decide whether to keep them.
    const proposed = this.proposals()
    if (proposed?.length) r = { ...r, heal: [...(r.heal ?? []), ...proposed].slice(0, MAX_SPOTS) }
    return r
  })
  /** Crop mode (R): the work in progress, or null. */
  readonly cropDraft = signal<CropDraft | null>(null)
  /** The mask being worked on (its index): its handles show on the photo, its sliders in the panel. */
  readonly selectedMask = signal<number | null>(null)
  /** Picking the point to focus on (background blur): the next click on the photo sets it. */
  readonly pickingFocus = signal(false)
  /** Bumped when a photo's depth or subject map becomes ready, so the preview renders again with it. */
  private readonly aiRevision = signal(0)
  private readonly depthAsked = new Set<number>()
  /** An AI mask being made (or its model downloaded): what the Masks section says meanwhile. */
  readonly maskBusy = signal<string | null>(null)
  /** Show the selected mask as a red tint over the photo (while placing it, or asked for). */
  readonly maskTint = signal(false)
  /** The selected mask, if it still exists (an undo can take it away). */
  readonly activeMask = computed(() => {
    const i = this.selectedMask()
    return i === null ? null : (this.recipe().masks?.[i] ?? null)
  })
  /** The heal tool (H): a click on the photo heals a spot there. */
  readonly healMode = signal(false)
  /** The spot being worked on (its index): its handles and source show on the photo. */
  readonly selectedSpot = signal<number | null>(null)
  /** Spot outlines drawn over the photo (the heals apply either way). */
  readonly spotsShown = signal(true)
  /** A new spot's radius (a fraction of the long edge): the last size you gave one. */
  readonly spotSize = signal(0.004)
  /** Specks "Find specks" proposes, shown healed until you add or drop them; null when not looking. */
  readonly proposals = signal<HealSpot[] | null>(null)
  readonly sensitivity = signal(50)
  readonly finding = signal(false)
  /** "Find specks" leaves the AI subject alone (a fish's fine bright detail isn't a speck). */
  readonly skipSubject = signal(true)
  /** How many specks the last search left out for being on the subject; null = no subject mask was used. */
  readonly onSubject = signal<number | null>(null)
  /** What a click or a drag with the heal tool makes: a heal (matched to its surroundings) or a clone (copied as is). */
  readonly brush = signal<'heal' | 'clone'>('heal')
  readonly spots = computed(() => this.recipe().heal ?? [])
  private readonly detect$ = new Subject<{
    id: number
    recipe: Recipe
    sensitivity: number
    skipSubject: boolean
  }>()

  /** The recipe for this photo has arrived (crop mode waits for it). */
  private readonly loaded = signal(false)
  private pendingCrop = false
  readonly looks = signal<LookInfo[]>([])
  /** A slider is being dragged: previews render at half size so they keep up. */
  readonly dragging = signal(false)
  /** Long edge the stage shows, in device pixels. */
  readonly size = signal(1600)
  readonly preview = signal<Preview | null>(null)
  readonly rendering = signal(false)
  readonly edited = computed(() => Object.keys(clean(this.recipe())).length > 0)

  /** Copied with Ctrl+Shift+C, for Ctrl+Shift+V. */
  private clipboard: Recipe | null = null
  private gestureBefore: Recipe | null = null
  private readonly save$ = new Subject<{ id: number; recipe: Recipe }>()

  constructor() {
    const destroy = inject(DestroyRef)

    // Live preview. auditTime: at most one request per frame while dragging; switchMap cancels the one in
    // flight (HttpClient aborts it), so the newest slider position always wins.
    combineLatest([
      toObservable(this.photoId),
      toObservable(this.previewRecipe),
      toObservable(this.size),
      toObservable(this.dragging),
    ])
      .pipe(
        auditTime(16),
        switchMap(([id, recipe, size, dragging]) => {
          if (id === null) return of(null)
          this.rendering.set(true)
          return this.http
            .post(
              `/api/develop/${id}/preview`,
              { recipe: clean(recipe), size: Math.round(dragging ? size / 2 : size) },
              { responseType: 'blob', observe: 'response' },
            )
            .pipe(
              map((res: HttpResponse<Blob>) => ({ res, id, geometry: geometryKey(recipe) })),
              catchError(() => of(null)),
            )
        }),
        takeUntilDestroyed(destroy),
      )
      .subscribe((r) => {
        this.rendering.set(false)
        if (!r?.res.body) return
        const old = this.preview()
        const header = r.res.headers.get('X-Yape-Histogram')
        this.preview.set({
          url: URL.createObjectURL(r.res.body),
          histogram: header ? (JSON.parse(header) as Histogram) : null,
          photoId: r.id,
          geometry: r.geometry,
        })
        if (old) URL.revokeObjectURL(old.url)
      })

    // Finding specks: again whenever the sensitivity moves; the newest request wins.
    this.detect$
      .pipe(
        debounceTime(150),
        switchMap(({ id, recipe, sensitivity, skipSubject }) => {
          this.finding.set(true)
          return this.http
            .post<{ spots: HealSpot[]; onSubject: number; subjectMasked: boolean }>(
              `/api/develop/${id}/heal/detect`,
              { recipe: clean(recipe), sensitivity, skipSubject },
            )
            .pipe(
              map((r) => ({ id, spots: r.spots, onSubject: r.subjectMasked ? r.onSubject : null })),
              catchError((e) => {
                this.notices.show(`Couldn't look for specks: ${errorText(e)}`, 'error')
                return of(null)
              }),
            )
        }),
        takeUntilDestroyed(destroy),
      )
      .subscribe((r) => {
        this.finding.set(false)
        if (r && this.photoId() === r.id && this.proposals() !== null) {
          this.proposals.set(r.spots)
          this.onSubject.set(r.onSubject)
        }
      })

    // Saved a moment after the last change (one request per pause, not per slider step).
    this.save$
      .pipe(
        debounceTime(400),
        switchMap(({ id, recipe }) => this.put([{ id, recipe }])),
        takeUntilDestroyed(destroy),
      )
      .subscribe()
  }

  register() {
    const current = () => this.marks.target()?.current() ?? null
    const targets = () => this.marks.target()?.ids() ?? []
    this.commands.register(
      {
        id: 'develop.auto',
        label: 'Auto (exposure, white balance, black and white points)',
        group: 'Develop',
        icon: 'ai',
        shortcut: 'Shift+A',
        when: () => this.photoId() !== null,
        run: () => this.auto(),
      },
      {
        id: 'develop.reset',
        label: 'Reset all edits',
        group: 'Develop',
        icon: 'refresh',
        when: () => this.photoId() !== null && this.edited(),
        run: () => this.replace({}, 'Reset'),
      },
      {
        id: 'develop.addGradient',
        label: 'Add a gradient mask (local adjustment)',
        group: 'Develop',
        icon: 'gradient',
        shortcut: 'M',
        when: () => this.photoId() !== null && !this.cropDraft(),
        run: () => this.addMask('linear', this.frameAspect()),
      },
      {
        id: 'develop.addRadial',
        label: 'Add a radial mask (local adjustment)',
        group: 'Develop',
        icon: 'radial',
        shortcut: 'Shift+M',
        when: () => this.photoId() !== null && !this.cropDraft(),
        run: () => this.addMask('radial', this.frameAspect()),
      },
      {
        id: 'develop.heal',
        label: 'Heal spots (click a speck to remove it)',
        group: 'Develop',
        icon: 'heal',
        shortcut: 'H',
        when: () => this.photoId() !== null && !this.cropDraft(),
        run: () => this.toggleHeal(!(this.healMode() && this.brush() === 'heal'), 'heal'),
      },
      {
        id: 'develop.clone',
        label: 'Clone (paint over something with a copy from elsewhere)',
        group: 'Develop',
        icon: 'heal',
        shortcut: 'C',
        when: () => this.photoId() !== null && !this.cropDraft(),
        run: () => this.toggleHeal(!(this.healMode() && this.brush() === 'clone'), 'clone'),
      },
      {
        id: 'develop.findSpecks',
        label: 'Find specks (small bright spots on a dark background)',
        group: 'Develop',
        icon: 'heal',
        when: () => this.photoId() !== null && !this.cropDraft(),
        run: () => this.findSpecks(),
      },
      {
        id: 'develop.copy',
        label: 'Copy edits',
        group: 'Develop',
        shortcut: 'Ctrl+Shift+C',
        when: () => !!current(),
        run: () => this.copy(current()!.id),
      },
      {
        id: 'develop.paste',
        label: 'Paste edits',
        group: 'Develop',
        shortcut: 'Ctrl+Shift+V',
        when: () => !!this.clipboard && targets().length > 0,
        run: () => this.paste(targets()),
      },
    )
  }

  /** Opens a photo in the panel: its saved recipe comes from the backend. */
  open(id: number) {
    if (this.photoId() === id) return
    this.photoId.set(id)
    this.recipe.set({})
    this.cropDraft.set(null)
    this.selectedMask.set(null)
    this.pickingFocus.set(false)
    this.selectedSpot.set(null)
    this.proposals.set(null)
    this.loaded.set(false)
    this.http.get<Recipe>(`/api/develop/${id}/recipe`).subscribe((r) => {
      if (this.photoId() !== id) return
      this.recipe.set(clean(r))
      this.loaded.set(true)
      if (this.pendingCrop) this.startCrop()
    })
  }

  /** Crop mode, starting from the photo's current geometry (once its recipe has arrived). */
  startCrop() {
    if (!this.loaded()) {
      this.pendingCrop = true
      return
    }
    this.pendingCrop = false
    const r = this.recipe()
    this.cropDraft.set({
      rotate: r.rotate ?? 0,
      angle: r.angle ?? 0,
      crop: r.crop ?? { x: 0, y: 0, w: 1, h: 1 },
      auto: !r.crop,
    })
  }

  applyCrop() {
    const d = this.cropDraft()
    if (!d) return
    this.cropDraft.set(null)
    this.replace(
      {
        ...this.recipe(),
        rotate: d.rotate,
        angle: d.angle || undefined,
        crop: isFull(d.crop) ? undefined : d.crop,
      },
      'Crop',
    )
  }

  cancelCrop() {
    this.cropDraft.set(null)
  }

  close() {
    this.cropDraft.set(null)
    this.selectedMask.set(null)
    this.selectedSpot.set(null)
    this.proposals.set(null)
    this.healMode.set(false)
    this.pendingCrop = false
    this.photoId.set(null)
    const old = this.preview()
    if (old) URL.revokeObjectURL(old.url)
    this.preview.set(null)
  }

  /**
   * A slider moved. 'start' and 'end' bracket a drag (one undo step for the whole drag); 'set' is a
   * one-off change (typed value, double-click reset, arrow key).
   */
  /** Picks a look (null: none) at full strength, as one undo step. */
  setLook(id: string | null) {
    this.hoverLook.set(undefined)
    const name = id ? (this.looks().find((l) => l.id === id)?.name ?? id) : 'None'
    this.replace({ ...this.recipe(), look: id ?? undefined, lookAmount: undefined }, `Look: ${name}`)
  }

  /** The looks the backend knows (built-in and imported .cube files); re-read when the picker opens. */
  loadLooks() {
    this.http.get<LookInfo[]>('/api/looks').subscribe((l) => this.looks.set(l))
  }

  setValue(key: SliderKey, value: number, phase: 'start' | 'move' | 'end' | 'set') {
    if (key === 'blur' && value > 0) this.ensureDepth()
    if (phase === 'start') {
      this.gestureBefore = this.recipe()
      this.dragging.set(true)
      return
    }
    const prior = this.recipe()
    // Keyboard steps on a focused slider arrive as move + end without a start.
    if (phase === 'move' && !this.gestureBefore) this.gestureBefore = prior
    this.recipe.update((r) => ({ ...r, [key]: value }))
    if (phase === 'move') return
    this.dragging.set(false)
    const before = phase === 'set' ? prior : (this.gestureBefore ?? prior)
    this.gestureBefore = null
    this.commit(
      before,
      key === LOOK_AMOUNT.key ? 'Look amount' : ALL_SLIDERS.find((s) => s.key === key)!.label,
    )
  }

  /**
   * Background blur works from a depth map (made once per photo; the model is downloaded once, after asking) and,
   * for the automatic focus, the subject mask — made too if its model is already there, never asked for.
   */
  private ensureDepth() {
    const id = this.photoId()
    if (id === null || this.depthAsked.has(id)) return
    this.depthAsked.add(id)
    this.maskBusy.set('Finding depth…')
    this.aiModels.prepare(id, 'depth').subscribe((ok) => {
      this.maskBusy.set(null)
      if (!ok) {
        this.depthAsked.delete(id)
        if (this.photoId() === id && this.recipe().blur)
          this.replace({ ...this.recipe(), blur: undefined }, 'Background blur')
        return
      }
      this.aiRevision.update((v) => v + 1)
      this.http
        .post(`/api/develop/${id}/masks/subject`, {})
        .pipe(catchError(() => of(null)))
        .subscribe((r) => r && this.aiRevision.update((v) => v + 1))
    })
  }

  /** Sets the point to focus on (frame fractions before the crop), or back to automatic with null. */
  setFocus(point: { x: number; y: number } | null) {
    this.pickingFocus.set(false)
    this.replace(
      { ...this.recipe(), focusX: point?.x, focusY: point?.y },
      point ? 'Focus point' : 'Automatic focus',
    )
  }

  /** Width / height of the open photo's frame (turned, before the crop): masks are drawn in it. */
  frameAspect(): number {
    const p = this.library.photos().find((x) => x.id === this.photoId())
    const w = p?.width ?? 3
    const h = p?.height ?? 2
    return (this.recipe().rotate ?? 0) % 2 ? h / w : w / h
  }

  /** A new mask (M: a gradient from the top, Shift+M: an ellipse in the middle), selected. */
  addMask(kind: 'linear' | 'radial', frameAspect: number) {
    const masks = this.recipe().masks ?? []
    if (masks.length >= 16) {
      this.notices.show('16 masks is the most a photo can have.')
      return
    }
    const mask: Mask =
      kind === 'linear'
        ? { kind, x1: 0.5, y1: 0, x2: 0.5, y2: 0.5 }
        : // Round on screen: the radii are fractions of width and height.
          { kind, cx: 0.5, cy: 0.5, rx: 0.2, ry: Math.min(0.2 * frameAspect, 0.45) }
    this.toggleHeal(false)
    this.replace(
      { ...this.recipe(), masks: [...masks, mask] },
      kind === 'linear' ? 'Add gradient' : 'Add radial',
    )
    this.selectedMask.set(masks.length)
  }

  /** A subject, background (the subject inverted) or sky mask — made by a model, after it's downloaded once. */
  addAiMask(which: 'subject' | 'background' | 'sky') {
    const id = this.photoId()
    if (id === null || this.maskBusy()) return
    const kind = which === 'sky' ? 'sky' : 'subject'
    // Measured on a laptop: sky well under a second; subject ~2 s on the GPU, 10–15 s on a CPU.
    this.maskBusy.set(which === 'sky' ? 'Finding the sky…' : 'Finding the subject…')
    this.aiModels.prepare(id, kind).subscribe((ok) => {
      this.maskBusy.set(null)
      if (!ok || this.photoId() !== id) return
      const masks = this.recipe().masks ?? []
      const mask: Mask = which === 'background' ? { kind, invert: true } : { kind }
      const label = { subject: 'Add subject', background: 'Add background', sky: 'Add sky' }[which]
      this.toggleHeal(false)
      this.replace({ ...this.recipe(), masks: [...masks, mask] }, label)
      this.selectedMask.set(masks.length)
    })
  }

  /**
   * The heal tool on or off (and which brush, heal or clone); on, masks and focus picking step aside (one tool on
   * the photo at a time).
   */
  toggleHeal(on = !this.healMode(), brush?: 'heal' | 'clone') {
    if (brush) this.brush.set(brush)
    this.healMode.set(on)
    if (on) {
      this.selectedMask.set(null)
      this.pickingFocus.set(false)
      this.spotsShown.set(true)
    } else {
      this.selectedSpot.set(null)
    }
  }

  /**
   * Heals (or clones, with the clone brush) a spot at (u, v) of the photo as shot — or a stroke from there through
   * `path` ([u1, v1, u2, v2, …]). Its source is picked by the backend first (on the proxy, a few ms), so what's
   * saved renders the same at every size; if that fails, it's picked at render time instead.
   */
  addSpot(u: number, v: number, path?: number[]) {
    const id = this.photoId()
    if (id === null) return
    if (this.spots().length >= MAX_SPOTS) {
      this.notices.show(`${MAX_SPOTS} spots is the most a photo can have.`)
      return
    }
    const spot: HealSpot = { x: u, y: v, r: this.spotSize() }
    if (this.brush() === 'clone') spot.mode = 'clone'
    if (path && path.length >= 2) spot.path = path.slice(0, MAX_PATH * 2)
    const label = `${spot.mode === 'clone' ? 'Clone' : 'Heal'} ${spot.path ? 'stroke' : 'spot'}`
    this.http
      .post<{ spots: HealSpot[] }>(`/api/develop/${id}/heal/sources`, {
        recipe: clean(this.recipe()),
        spots: [spot],
      })
      .pipe(
        map((r) => r.spots[0] ?? spot),
        catchError(() => of(spot)),
      )
      .subscribe((s) => {
        if (this.photoId() !== id) return
        const spots = this.spots()
        this.replace({ ...this.recipe(), heal: [...spots, s] }, label)
        this.selectedSpot.set(spots.length)
      })
  }

  /** Changes spot i (moved, resized, its source dragged) with the same gesture phases as a slider. */
  updateSpot(
    i: number,
    patch: Partial<HealSpot>,
    phase: 'start' | 'move' | 'end' | 'set',
    label = 'Heal spot',
  ) {
    if (phase === 'start') {
      this.gestureBefore = this.recipe()
      this.dragging.set(true)
      return
    }
    const prior = this.recipe()
    if (phase === 'move' && !this.gestureBefore) this.gestureBefore = prior
    if (patch.r !== undefined) this.spotSize.set(patch.r)
    this.recipe.update((r) => ({
      ...r,
      heal: (r.heal ?? []).map((s, j) => (j === i ? { ...s, ...patch } : s)),
    }))
    if (phase === 'move') return
    this.dragging.set(false)
    const before = phase === 'set' ? prior : (this.gestureBefore ?? prior)
    this.gestureBefore = null
    this.commit(before, label)
  }

  removeSpot(i: number) {
    const heal = [...this.spots()]
    heal.splice(i, 1)
    this.selectedSpot.set(null)
    this.replace({ ...this.recipe(), heal }, 'Remove spot')
  }

  clearSpots() {
    this.selectedSpot.set(null)
    this.replace({ ...this.recipe(), heal: undefined }, 'Remove all spots')
  }

  /** Looks for specks (again at each sensitivity change while the proposals are up). */
  findSpecks() {
    const id = this.photoId()
    if (id === null) return
    if (this.proposals() === null) {
      this.proposals.set([])
      this.onSubject.set(null)
    }
    this.detect$.next({
      id,
      recipe: this.recipe(),
      sensitivity: this.sensitivity(),
      skipSubject: this.skipSubject(),
    })
  }

  setSensitivity(value: number, phase: 'start' | 'move' | 'end' | 'set') {
    if (phase === 'start') return
    this.sensitivity.set(value)
    if (phase !== 'move') this.findSpecks()
  }

  acceptProposals() {
    const found = this.proposals() ?? []
    this.proposals.set(null)
    if (!found.length) return
    const heal = [...this.spots(), ...found].slice(0, MAX_SPOTS)
    this.replace({ ...this.recipe(), heal }, `Heal ${found.length} speck${found.length > 1 ? 's' : ''}`)
  }

  discardProposals() {
    this.proposals.set(null)
    this.onSubject.set(null)
    this.finding.set(false)
  }

  /** Whether "Find specks" skips the subject; looked for again at once while proposals are up. */
  setSkipSubject(on: boolean) {
    this.skipSubject.set(on)
    if (this.proposals() !== null) this.findSpecks()
  }

  removeMask(i: number) {
    const masks = [...(this.recipe().masks ?? [])]
    masks.splice(i, 1)
    this.selectedMask.set(null)
    this.replace({ ...this.recipe(), masks }, 'Remove mask')
  }

  /**
   * Changes mask i — a slider, a handle on the photo, invert — with the same gesture phases as setValue: a
   * whole drag is one undo step.
   */
  updateMask(i: number, patch: Partial<Mask>, phase: 'start' | 'move' | 'end' | 'set', label = 'Mask') {
    if (phase === 'start') {
      this.gestureBefore = this.recipe()
      this.dragging.set(true)
      return
    }
    const prior = this.recipe()
    if (phase === 'move' && !this.gestureBefore) this.gestureBefore = prior
    this.recipe.update((r) => ({
      ...r,
      masks: (r.masks ?? []).map((m, j) => (j === i ? { ...m, ...patch } : m)),
    }))
    if (phase === 'move') return
    this.dragging.set(false)
    const before = phase === 'set' ? prior : (this.gestureBefore ?? prior)
    this.gestureBefore = null
    this.commit(before, label)
  }

  /** Replaces the whole recipe (Auto, Reset, a section reset) as one undo step. */
  replace(recipe: Recipe, label: string) {
    const before = this.recipe()
    this.recipe.set(clean(recipe))
    this.commit(before, label)
  }

  private commit(before: Recipe, label: string) {
    const id = this.photoId()
    const after = clean(this.recipe())
    if (id === null || same(before, after)) return
    this.save$.next({ id, recipe: after })
    this.undo.push({
      label,
      undo: () => this.restore(id, before),
      redo: () => this.restore(id, after),
    })
  }

  private restore(id: number, recipe: Recipe) {
    if (this.photoId() === id) this.recipe.set(clean(recipe))
    this.put([{ id, recipe }]).subscribe()
  }

  private put(items: { id: number; recipe: Recipe }[]) {
    return this.http
      .put<{ before: { id: number; recipe: Recipe }[] }>('/api/develop/recipes', {
        items: items.map((i) => ({ id: i.id, recipe: clean(i.recipe) })),
      })
      .pipe(
        catchError((e) => {
          this.notices.show(`Couldn't save the edit: ${errorText(e)}`, 'error')
          return of(null)
        }),
      )
  }

  auto() {
    const id = this.photoId()
    if (id === null) return
    this.http.post<Recipe>(`/api/develop/${id}/auto`, {}).subscribe({
      // Auto fills the sliders it knows; the rest of the edit (clarity, grain…) stays.
      next: (r) => this.photoId() === id && this.replace({ ...this.recipe(), ...r }, 'Auto'),
      error: (e) => this.notices.show(`Auto failed: ${errorText(e)}`, 'error'),
    })
  }

  copy(id: number) {
    const fromPanel = this.photoId() === id
    ;(fromPanel ? of(this.recipe()) : this.http.get<Recipe>(`/api/develop/${id}/recipe`)).subscribe((r) => {
      this.clipboard = clean(r)
      const n = Object.keys(this.clipboard).length
      this.notices.show(n ? `Copied ${n} edit${n > 1 ? 's' : ''}.` : 'Copied: no edits (pasting resets).')
    })
  }

  /** Pastes the copied recipe onto these photos (the whole recipe: it replaces theirs), as one undo step. */
  paste(ids: number[]) {
    const recipe = this.clipboard
    if (!recipe || !ids.length) return
    const after = ids.map((id) => ({ id, recipe }))
    this.put(after)
      .pipe(filter((r): r is NonNullable<typeof r> => !!r))
      .subscribe(({ before }) => {
        const open = this.photoId()
        if (open !== null && ids.includes(open)) this.recipe.set(recipe)
        const label = `Paste edits${ids.length > 1 ? ` (${ids.length} photos)` : ''}`
        this.undo.push({
          label,
          undo: () => this.putAll(before),
          redo: () => this.putAll(after),
        })
        this.notices.show(`Pasted onto ${ids.length} photo${ids.length > 1 ? 's' : ''}.`)
      })
  }

  private putAll(items: { id: number; recipe: Recipe }[]) {
    const open = untracked(this.photoId)
    const mine = items.find((i) => i.id === open)
    if (mine) this.recipe.set(clean(mine.recipe))
    this.put(items).subscribe()
  }
}
