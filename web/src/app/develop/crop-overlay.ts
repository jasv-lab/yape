import {
  ChangeDetectionStrategy,
  Component,
  computed,
  DestroyRef,
  effect,
  ElementRef,
  inject,
  input,
  signal,
  untracked,
  viewChild,
} from '@angular/core'
import { Photo } from '../library/library'
import { Icon } from '../ui/icon'
import { CropDraft, Develop, Rect } from './develop'

type Handle = 'move' | 'n' | 's' | 'e' | 'w' | 'nw' | 'ne' | 'sw' | 'se'

const ASPECTS: { label: string; ratio: number | 'original' | null }[] = [
  { label: 'Free', ratio: null },
  { label: 'Original', ratio: 'original' },
  { label: '1:1', ratio: 1 },
  { label: '4:5', ratio: 4 / 5 },
  { label: '3:2', ratio: 3 / 2 },
  { label: '16:9', ratio: 16 / 9 },
]
const MIN = 0.02
const FULL: Rect = { x: 0, y: 0, w: 1, h: 1 }

/**
 * Crop and rotate (docs/ui.md §5, Telegram's layout): the whole frame with the crop box over it, the rest
 * dimmed; thirds while you work (a finer grid while straightening); aspect pills, quarter turns and a
 * straighten slider underneath. The box can't leave the turned photo: every drag is checked against it and
 * stops at the edge. Enter applies (one undo step), Esc cancels.
 *
 * Geometry matches the renderer (Develop/Renderer.cs Geometry): the frame is the photo after quarter turns;
 * straightening turns the photo clockwise inside a frame of the same size; the crop is a rectangle of that
 * frame, in fractions.
 */
@Component({
  selector: 'y-crop-overlay',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [Icon],
  host: { class: 'absolute inset-0 z-[5] flex flex-col bg-canvas' },
  template: `
    @let f = frameBox();
    @let c = draft().crop;
    <div #area class="area relative min-h-0 flex-1 overflow-hidden">
      <div
        class="frame"
        [style.left.px]="f.x"
        [style.top.px]="f.y"
        [style.width.px]="f.w"
        [style.height.px]="f.h"
      >
        @if (imageUrl(); as url) {
          <img [src]="url" alt="" draggable="false" [style.transform]="'rotate(' + draft().angle + 'deg)'" />
        }
      </div>
      <div
        class="box"
        [class.fine]="straightening()"
        [style.left.px]="f.x + c.x * f.w"
        [style.top.px]="f.y + c.y * f.h"
        [style.width.px]="c.w * f.w"
        [style.height.px]="c.h * f.h"
        (pointerdown)="start($event, 'move')"
      >
        <div class="grid"></div>
        @for (h of handles(); track h) {
          <span class="handle" [attr.data-h]="h" (pointerdown)="start($event, h)"></span>
        }
      </div>
    </div>

    <div
      class="bar flex shrink-0 flex-wrap items-center gap-2 border-t border-line bg-bg px-3 py-2 text-[12px]"
    >
      @for (a of aspects; track a.label) {
        <button class="seg" [class.on]="aspectLabel() === a.label" (click)="setAspect(a.ratio, a.label)">
          {{ a.label }}
        </button>
      }
      <button class="icon-btn" title="Swap portrait / landscape · X" [disabled]="!ratio()" (click)="swap()">
        <y-icon name="swap" [size]="15" />
      </button>
      <span class="mx-1 h-5 w-px bg-line"></span>
      <button class="icon-btn" title="Rotate left" (click)="turn(-1)">
        <y-icon name="rotate-left" [size]="15" />
      </button>
      <button class="icon-btn" title="Rotate right" (click)="turn(1)">
        <y-icon name="rotate-right" [size]="15" />
      </button>
      <span class="ml-2 text-muted">Straighten</span>
      <input
        type="range"
        class="w-48 accent-[var(--accent)]"
        min="-45"
        max="45"
        step="0.1"
        [value]="draft().angle"
        (pointerdown)="straightening.set(true)"
        (input)="setAngle($any($event.target).valueAsNumber)"
        (change)="straightening.set(false)"
        (dblclick)="setAngle(0)"
        title="Double-click: 0°"
        aria-label="Straighten"
      />
      <span class="w-12 tabular-nums" [class.text-accent]="draft().angle !== 0"
        >{{ draft().angle.toFixed(1) }}°</span
      >
      <span class="flex-1"></span>
      <button class="btn h-7" (click)="reset()">Reset</button>
      <button class="btn h-7" title="Esc" (click)="develop.cancelCrop()">Cancel</button>
      <button class="btn btn-primary h-7" title="Enter" (click)="develop.applyCrop()">Done</button>
    </div>
  `,
  styles: `
    .frame {
      position: absolute;
    }
    .frame img {
      position: absolute;
      inset: 0;
      width: 100%;
      height: 100%;
    }
    .box {
      position: absolute;
      cursor: move;
      touch-action: none;
      /* Everything outside the crop, dimmed. */
      box-shadow:
        0 0 0 1px rgb(255 255 255 / 0.9),
        0 0 0 9999px rgb(18 18 18 / 0.62);
    }
    .grid {
      position: absolute;
      inset: 0;
      pointer-events: none;
      background:
        linear-gradient(
          to right,
          transparent calc(33.333% - 0.5px),
          rgb(255 255 255 / 0.45) 33.333%,
          transparent calc(33.333% + 0.5px)
        ),
        linear-gradient(
          to right,
          transparent calc(66.666% - 0.5px),
          rgb(255 255 255 / 0.45) 66.666%,
          transparent calc(66.666% + 0.5px)
        ),
        linear-gradient(
          to bottom,
          transparent calc(33.333% - 0.5px),
          rgb(255 255 255 / 0.45) 33.333%,
          transparent calc(33.333% + 0.5px)
        ),
        linear-gradient(
          to bottom,
          transparent calc(66.666% - 0.5px),
          rgb(255 255 255 / 0.45) 66.666%,
          transparent calc(66.666% + 0.5px)
        );
    }
    /* While straightening: a fine grid to line the horizon up against. */
    .box.fine .grid {
      background-image:
        repeating-linear-gradient(to right, rgb(255 255 255 / 0.3) 0 1px, transparent 1px 12.5%),
        repeating-linear-gradient(to bottom, rgb(255 255 255 / 0.3) 0 1px, transparent 1px 12.5%);
    }
    .handle {
      position: absolute;
      width: 14px;
      height: 14px;
      margin: -7px 0 0 -7px;
      border-radius: 3px;
      background: #fff;
      box-shadow: 0 0 0 1px rgb(0 0 0 / 0.4);
      touch-action: none;
    }
    .handle[data-h='nw'] {
      left: 0;
      top: 0;
      cursor: nwse-resize;
    }
    .handle[data-h='ne'] {
      left: 100%;
      top: 0;
      cursor: nesw-resize;
    }
    .handle[data-h='sw'] {
      left: 0;
      top: 100%;
      cursor: nesw-resize;
    }
    .handle[data-h='se'] {
      left: 100%;
      top: 100%;
      cursor: nwse-resize;
    }
    .handle[data-h='n'] {
      left: 50%;
      top: 0;
      cursor: ns-resize;
      width: 22px;
      height: 8px;
      margin: -4px 0 0 -11px;
    }
    .handle[data-h='s'] {
      left: 50%;
      top: 100%;
      cursor: ns-resize;
      width: 22px;
      height: 8px;
      margin: -4px 0 0 -11px;
    }
    .handle[data-h='w'] {
      left: 0;
      top: 50%;
      cursor: ew-resize;
      width: 8px;
      height: 22px;
      margin: -11px 0 0 -4px;
    }
    .handle[data-h='e'] {
      left: 100%;
      top: 50%;
      cursor: ew-resize;
      width: 8px;
      height: 22px;
      margin: -11px 0 0 -4px;
    }
    .seg {
      height: 24px;
      padding: 0 9px;
      border-radius: 12px;
      color: var(--fg-muted);
    }
    .seg:hover {
      background: var(--bg-hover);
    }
    .seg.on {
      background: var(--bg-selected);
      color: var(--fg);
    }
  `,
})
export class CropOverlay {
  protected readonly develop = inject(Develop)
  private readonly area = viewChild.required<ElementRef<HTMLElement>>('area')

  readonly photo = input.required<Photo>()

  protected readonly aspects = ASPECTS
  protected readonly draft = computed(() => this.develop.cropDraft()!)
  protected readonly straightening = signal(false)
  private readonly areaSize = signal({ w: 0, h: 0 })
  /** The aspect lock, as pixel width / height; null = free. */
  protected readonly ratio = signal<number | null>(null)
  protected readonly aspectLabel = signal('Free')

  /** The frame in photo pixels: the photo after quarter turns. */
  private readonly frame = computed(() => {
    const p = this.photo()
    const w = p.width ?? 3
    const h = p.height ?? 2
    return this.draft().rotate % 2 ? { w: h, h: w } : { w, h }
  })

  /** The frame on screen, fitted into the area with room for the handles. */
  protected readonly frameBox = computed(() => {
    const { w: aw, h: ah } = this.areaSize()
    const { w, h } = this.frame()
    const k = Math.max(0.0001, Math.min((aw - 48) / w, (ah - 48) / h))
    return { x: (aw - w * k) / 2, y: (ah - h * k) / 2, w: w * k, h: h * k }
  })

  protected readonly handles = computed((): Handle[] =>
    this.ratio() ? ['nw', 'ne', 'sw', 'se'] : ['nw', 'n', 'ne', 'e', 'se', 's', 'sw', 'w'],
  )

  /** The render of the whole frame (quarter turns applied, no straightening or crop) once it has arrived. */
  protected readonly imageUrl = computed(() => {
    const p = this.develop.preview()
    return p && p.photoId === this.photo().id && p.geometry === `${this.draft().rotate}||` ? p.url : null
  })

  private drag: { handle: Handle; x: number; y: number; rect: Rect } | null = null

  constructor() {
    const observer = new ResizeObserver(([e]) =>
      this.areaSize.set({ w: e.contentRect.width, h: e.contentRect.height }),
    )
    effect(() => {
      const el = this.area().nativeElement
      untracked(() => this.areaSize.set({ w: el.clientWidth, h: el.clientHeight }))
      observer.observe(el)
    })
    inject(DestroyRef).onDestroy(() => observer.disconnect())
  }

  // --- geometry -------------------------------------------------------------------------------------------

  /** Is a frame point (pixels) on the photo, which is turned by `angle` clockwise about the frame's center? */
  private onPhoto(px: number, py: number, angle: number): boolean {
    const { w, h } = this.frame()
    const t = (-angle * Math.PI) / 180
    const dx = px - w / 2
    const dy = py - h / 2
    const x = dx * Math.cos(t) - dy * Math.sin(t) + w / 2
    const y = dx * Math.sin(t) + dy * Math.cos(t) + h / 2
    const e = 0.5
    return x >= -e && x <= w + e && y >= -e && y <= h + e
  }

  private valid(r: Rect, angle = this.draft().angle): boolean {
    if (r.w < MIN || r.h < MIN || r.x < -1e-6 || r.y < -1e-6 || r.x + r.w > 1 + 1e-6 || r.y + r.h > 1 + 1e-6)
      return false
    const { w, h } = this.frame()
    return [
      [r.x, r.y],
      [r.x + r.w, r.y],
      [r.x, r.y + r.h],
      [r.x + r.w, r.y + r.h],
    ].every(([x, y]) => this.onPhoto(x * w, y * h, angle))
  }

  /** The largest rect of this aspect (pixel w/h) centered in the frame that stays on the photo. */
  private fit(ratio: number, angle: number): Rect {
    const { w, h } = this.frame()
    let wpx = Math.min(w, h * ratio)
    let hpx = wpx / ratio
    let lo = 0
    let hi = 1
    for (let i = 0; i < 24; i++) {
      const s = (lo + hi) / 2
      if (this.valid(this.centered((wpx * s) / w, (hpx * s) / h), angle)) lo = s
      else hi = s
    }
    wpx *= lo
    hpx *= lo
    return this.centered(wpx / w, hpx / h)
  }

  private centered(rw: number, rh: number): Rect {
    return { x: (1 - rw) / 2, y: (1 - rh) / 2, w: rw, h: rh }
  }

  /** The current crop's aspect in pixels. */
  private currentRatio(): number {
    const { w, h } = this.frame()
    const c = this.draft().crop
    return (c.w * w) / (c.h * h)
  }

  private set(patch: Partial<CropDraft>) {
    this.develop.cropDraft.update((d) => (d ? { ...d, ...patch } : d))
  }

  // --- actions --------------------------------------------------------------------------------------------

  protected setAspect(ratio: number | 'original' | null, label: string) {
    const { w, h } = this.frame()
    const r = ratio === 'original' ? w / h : ratio
    // Keep the orientation the crop already has (a portrait crop stays portrait).
    const oriented = r && this.currentRatio() < 1 !== r < 1 && r !== 1 ? 1 / r : r
    this.ratio.set(oriented)
    this.aspectLabel.set(label)
    this.set({ crop: this.fit(oriented ?? w / h, this.draft().angle), auto: true })
  }

  swap() {
    const r = this.ratio()
    if (!r) return
    this.ratio.set(1 / r)
    this.set({ crop: this.fit(1 / r, this.draft().angle), auto: true })
  }

  protected turn(dir: 1 | -1) {
    this.set({ rotate: (this.draft().rotate + dir + 4) % 4, crop: FULL, auto: true })
    const { w, h } = this.frame()
    this.set({ crop: this.fit(this.ratio() ?? w / h, this.draft().angle) })
  }

  /**
   * Straightening: a crop you haven't touched keeps being the largest that fits; one you drew shrinks
   * (about its center) only as far as it has to.
   */
  protected setAngle(angle: number) {
    const d = this.draft()
    if (d.auto) {
      const { w, h } = this.frame()
      this.set({ angle, crop: this.fit(this.ratio() ?? w / h, angle) })
      return
    }
    let crop = d.crop
    if (!this.valid(crop, angle)) {
      const cx = crop.x + crop.w / 2
      const cy = crop.y + crop.h / 2
      let lo = 0
      let hi = 1
      for (let i = 0; i < 24; i++) {
        const s = (lo + hi) / 2
        const r = { x: cx - (crop.w * s) / 2, y: cy - (crop.h * s) / 2, w: crop.w * s, h: crop.h * s }
        if (this.valid(r, angle)) lo = s
        else hi = s
      }
      crop = { x: cx - (crop.w * lo) / 2, y: cy - (crop.h * lo) / 2, w: crop.w * lo, h: crop.h * lo }
    }
    this.set({ angle, crop })
  }

  protected reset() {
    this.ratio.set(null)
    this.aspectLabel.set('Free')
    this.set({ rotate: 0, angle: 0, crop: FULL, auto: true })
  }

  /** Keys while cropping (the photo view hands them over): Enter, Esc, X. */
  onKey(e: KeyboardEvent): boolean {
    if (e.key === 'Enter') this.develop.applyCrop()
    else if (e.key === 'Escape') this.develop.cancelCrop()
    else if (e.key.toLowerCase() === 'x') this.swap()
    else return false
    return true
  }

  // --- dragging -------------------------------------------------------------------------------------------

  protected start(e: PointerEvent, handle: Handle) {
    if (e.button !== 0) return
    e.stopPropagation()
    e.preventDefault()
    ;(e.target as HTMLElement).setPointerCapture(e.pointerId)
    this.drag = { handle, x: e.clientX, y: e.clientY, rect: this.draft().crop }
    const move = (m: PointerEvent) => this.moveTo(m)
    const up = () => {
      window.removeEventListener('pointermove', move)
      window.removeEventListener('pointerup', up)
      this.drag = null
    }
    window.addEventListener('pointermove', move)
    window.addEventListener('pointerup', up)
  }

  private moveTo(e: PointerEvent) {
    const d = this.drag
    if (!d) return
    const f = this.frameBox()
    const dx = (e.clientX - d.x) / f.w
    const dy = (e.clientY - d.y) / f.h
    // As far along the pointer's path as stays valid: the box stops at the photo's edge, it doesn't jump.
    if (this.valid(this.propose(d, dx, dy))) {
      this.set({ crop: this.propose(d, dx, dy), auto: false })
      return
    }
    let lo = 0
    let hi = 1
    for (let i = 0; i < 16; i++) {
      const t = (lo + hi) / 2
      if (this.valid(this.propose(d, dx * t, dy * t))) lo = t
      else hi = t
    }
    if (lo > 0) this.set({ crop: this.propose(d, dx * lo, dy * lo), auto: false })
  }

  private propose(d: { handle: Handle; rect: Rect }, dx: number, dy: number): Rect {
    const r = d.rect
    if (d.handle === 'move') return { ...r, x: r.x + dx, y: r.y + dy }
    const h = d.handle
    let x0 = r.x
    let y0 = r.y
    let x1 = r.x + r.w
    let y1 = r.y + r.h
    if (h.includes('w')) x0 += dx
    if (h.includes('e')) x1 += dx
    if (h.includes('n')) y0 += dy
    if (h.includes('s')) y1 += dy
    const ratio = this.ratio()
    if (ratio && h.length === 2) {
      // Locked aspect: the width leads, the height follows; the opposite corner stays put.
      const { w, h: fh } = this.frame()
      const width = Math.max(MIN, x1 - x0)
      const height = (width * w) / ratio / fh
      if (h.includes('n')) y0 = y1 - height
      else y1 = y0 + height
    }
    return { x: Math.min(x0, x1), y: Math.min(y0, y1), w: Math.abs(x1 - x0), h: Math.abs(y1 - y0) }
  }
}
