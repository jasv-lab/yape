import {
  ChangeDetectionStrategy,
  Component,
  computed,
  effect,
  ElementRef,
  inject,
  input,
  signal,
  untracked,
  viewChild,
} from '@angular/core'
import { withToken } from '../core/token'
import { Develop, isAiMask, Mask, maskAlpha, Rect } from './develop'

type Handle = 'center' | 'u' | 'v' | 'rotate' | 'start' | 'end'

interface Drag {
  handle: Handle
  index: number
  mask: Mask
  /** Pointer position at the start, in box px. */
  x: number
  y: number
}

const FULL: Rect = { x: 0, y: 0, w: 1, h: 1 }
/** The tint is drawn at a third of the box's resolution: smooth enough, cheap enough to redraw per move. */
const TINT_STEP = 3

/**
 * The selected mask over the photo (docs/ui.md §4, *Masks*): its outline and handles, and — while you drag
 * one, or with the eye on — a red tint showing where it works and how strongly. Lives inside the photo
 * view's photo box, so zoom and pan move it along. Mask coordinates are fractions of the frame before the
 * crop; the box shows the cropped photo, so everything goes through the crop rectangle.
 *
 * Radial: drag the middle to move, the dot on the long side and the one below to size, the one on the stick
 * above to turn. Gradient: drag either line's dot (full effect at the solid one, none past the dashed one) or
 * the middle one to move both.
 */
@Component({
  selector: 'y-mask-overlay',
  changeDetection: ChangeDetectionStrategy.OnPush,
  host: { class: 'pointer-events-none absolute inset-0 z-[2]' },
  template: `
    <canvas #tint class="absolute inset-0 h-full w-full" [class.hidden]="!showTint() || !!aiTint()"></canvas>
    @if (aiTint(); as url) {
      <!-- AI masks can't be computed here: the backend draws their tint (Ai/AiEndpoints.cs /img/mask). -->
      <img
        [src]="url"
        alt=""
        draggable="false"
        class="absolute inset-0 h-full w-full"
        [class.hidden]="!showTint()"
      />
    }
    @if (shape(); as s) {
      <svg class="absolute inset-0 h-full w-full overflow-visible" [attr.viewBox]="'0 0 ' + w() + ' ' + h()">
        @if (s.kind === 'radial') {
          <g [attr.transform]="'rotate(' + s.deg + ' ' + s.cx + ' ' + s.cy + ')'">
            <ellipse class="line" [attr.cx]="s.cx" [attr.cy]="s.cy" [attr.rx]="s.rx" [attr.ry]="s.ry" />
            <ellipse
              class="line dashed"
              [attr.cx]="s.cx"
              [attr.cy]="s.cy"
              [attr.rx]="s.rx * s.inner"
              [attr.ry]="s.ry * s.inner"
            />
            <line
              class="line"
              [attr.x1]="s.cx"
              [attr.y1]="s.cy - s.ry"
              [attr.x2]="s.cx"
              [attr.y2]="s.cy - s.ry - 22"
            />
          </g>
          @for (p of s.handles; track p.h) {
            <circle
              class="handle"
              [class.small]="p.h !== 'center'"
              [attr.cx]="p.x"
              [attr.cy]="p.y"
              [attr.r]="p.h === 'center' ? 7 : 5"
              (pointerdown)="start($event, p.h)"
              (click)="$event.stopPropagation()"
              (mousedown)="$event.stopPropagation()"
            >
              <title>{{ titles[p.h] }}</title>
            </circle>
          }
        } @else {
          <line class="line" [attr.x1]="s.a1.x" [attr.y1]="s.a1.y" [attr.x2]="s.a2.x" [attr.y2]="s.a2.y" />
          <line
            class="line dashed"
            [attr.x1]="s.b1.x"
            [attr.y1]="s.b1.y"
            [attr.x2]="s.b2.x"
            [attr.y2]="s.b2.y"
          />
          <line
            class="line faint"
            [attr.x1]="s.p1.x"
            [attr.y1]="s.p1.y"
            [attr.x2]="s.p2.x"
            [attr.y2]="s.p2.y"
          />
          @for (p of s.handles; track p.h) {
            <circle
              class="handle"
              [class.small]="p.h !== 'center'"
              [attr.cx]="p.x"
              [attr.cy]="p.y"
              [attr.r]="p.h === 'center' ? 7 : 5"
              (pointerdown)="start($event, p.h)"
              (click)="$event.stopPropagation()"
              (mousedown)="$event.stopPropagation()"
            >
              <title>{{ titles[p.h] }}</title>
            </circle>
          }
        }
      </svg>
    }
  `,
  styles: `
    .line {
      fill: none;
      stroke: white;
      stroke-width: 1.5;
      filter: drop-shadow(0 0 1px rgb(0 0 0 / 0.9));
      vector-effect: non-scaling-stroke;
    }
    .dashed {
      stroke-dasharray: 5 4;
    }
    .faint {
      stroke-opacity: 0.5;
      stroke-dasharray: 2 4;
    }
    .handle {
      pointer-events: auto;
      cursor: grab;
      fill: white;
      stroke: rgb(0 0 0 / 0.65);
      stroke-width: 1.5;
    }
    .handle.small {
      fill: var(--accent);
      stroke: white;
    }
    .handle:active {
      cursor: grabbing;
    }
  `,
})
export class MaskOverlay {
  private readonly develop = inject(Develop)

  /** The photo box, in CSS px. */
  readonly w = input.required<number>()
  readonly h = input.required<number>()

  private readonly canvas = viewChild.required<ElementRef<HTMLCanvasElement>>('tint')
  private readonly drag = signal<Drag | null>(null)
  /** A moment of tint when an AI mask is picked: there are no handles to show where it is. */
  private readonly flash = signal(false)
  protected readonly showTint = computed(
    () => this.develop.maskTint() || this.drag() !== null || this.flash(),
  )

  /**
   * An AI mask's tint image: only what moves it is in the URL (the geometry and the mask's kind and invert),
   * so slider changes don't reload it.
   */
  protected readonly aiTint = computed(() => {
    const m = this.develop.activeMask()
    const id = this.develop.photoId()
    if (!m || !isAiMask(m) || id === null) return null
    const r = this.develop.recipe()
    const geometry = {
      rotate: r.rotate,
      angle: r.angle,
      crop: r.crop,
      masks: [{ kind: m.kind, invert: m.invert }],
    }
    const size = Math.min(1024, Math.round(Math.max(this.w(), this.h()) * devicePixelRatio))
    return withToken(`/img/mask/${id}/0?s=${size}&r=${encodeURIComponent(JSON.stringify(geometry))}`)
  })

  protected readonly titles: Record<Handle, string> = {
    center: 'Drag to move',
    u: 'Drag to resize',
    v: 'Drag to resize',
    rotate: 'Drag to turn',
    start: 'Full effect from here',
    end: 'No effect from here',
  }

  private readonly crop = computed(() => this.develop.recipe().crop ?? FULL)

  /** Frame fractions → box px. */
  private toBox(fx: number, fy: number) {
    const c = this.crop()
    return { x: ((fx - c.x) / c.w) * this.w(), y: ((fy - c.y) / c.h) * this.h() }
  }

  /** Box px → frame fractions. */
  private toFrame(x: number, y: number) {
    const c = this.crop()
    return { x: c.x + (x / this.w()) * c.w, y: c.y + (y / this.h()) * c.h }
  }

  /** The mask in box px, with where its handles are. */
  protected readonly shape = computed(() => {
    const m = this.develop.activeMask()
    if (!m || isAiMask(m) || !this.w() || !this.h()) return null
    const c = this.crop()
    if (m.kind === 'radial') {
      const { x: cx, y: cy } = this.toBox(m.cx ?? 0.5, m.cy ?? 0.5)
      const rx = ((m.rx ?? 0.2) * this.w()) / c.w
      const ry = ((m.ry ?? 0.2) * this.h()) / c.h
      const deg = m.rotation ?? 0
      const t = (deg * Math.PI) / 180
      const [cos, sin] = [Math.cos(t), Math.sin(t)]
      const inner = 1 - Math.min(1, Math.max(0.02, (m.feather ?? 50) / 100))
      return {
        kind: 'radial' as const,
        cx,
        cy,
        rx,
        ry,
        deg,
        inner,
        handles: [
          { h: 'center' as Handle, x: cx, y: cy },
          { h: 'u' as Handle, x: cx + rx * cos, y: cy + rx * sin },
          { h: 'v' as Handle, x: cx - ry * sin, y: cy + ry * cos },
          { h: 'rotate' as Handle, x: cx + (ry + 22) * sin, y: cy - (ry + 22) * cos },
        ],
      }
    }
    const p1 = this.toBox(m.x1 ?? 0.5, m.y1 ?? 0)
    const p2 = this.toBox(m.x2 ?? 0.5, m.y2 ?? 0.5)
    const len = Math.hypot(p2.x - p1.x, p2.y - p1.y) || 1
    // Across the gradient, long enough to cross the whole box; the SVG clips nothing, the stage does.
    const L = this.w() + this.h()
    const n = { x: (-(p2.y - p1.y) / len) * L, y: ((p2.x - p1.x) / len) * L }
    return {
      kind: 'linear' as const,
      p1,
      p2,
      a1: { x: p1.x - n.x, y: p1.y - n.y },
      a2: { x: p1.x + n.x, y: p1.y + n.y },
      b1: { x: p2.x - n.x, y: p2.y - n.y },
      b2: { x: p2.x + n.x, y: p2.y + n.y },
      handles: [
        { h: 'start' as Handle, x: p1.x, y: p1.y },
        { h: 'end' as Handle, x: p2.x, y: p2.y },
        { h: 'center' as Handle, x: (p1.x + p2.x) / 2, y: (p1.y + p2.y) / 2 },
      ],
    }
  })

  constructor() {
    let flashTimer: ReturnType<typeof setTimeout> | undefined
    // Keyed by which mask is picked (not its sliders), so moving a slider doesn't flash it again.
    const picked = computed(() => {
      const m = this.develop.activeMask()
      return m && isAiMask(m) ? `${this.develop.selectedMask()}:${m.kind}:${m.invert}` : null
    })
    effect(() => {
      if (!picked()) return
      untracked(() => {
        this.flash.set(true)
        clearTimeout(flashTimer)
        flashTimer = setTimeout(() => this.flash.set(false), 1600)
      })
    })

    // The tint: the mask's strength, red, at a third of the resolution (the canvas scales it up smoothly).
    effect(() => {
      const m = this.develop.activeMask()
      const show = this.showTint()
      const el = this.canvas().nativeElement
      if (!m || !show || isAiMask(m)) return
      const w = this.w()
      const h = this.h()
      const c = this.crop()
      const cw = Math.max(1, Math.ceil(w / TINT_STEP))
      const ch = Math.max(1, Math.ceil(h / TINT_STEP))
      if (el.width !== cw) el.width = cw
      if (el.height !== ch) el.height = ch
      const ctx = el.getContext('2d')
      if (!ctx) return
      const img = ctx.createImageData(cw, ch)
      // The frame (before the crop) in box px, and where the box starts in it.
      const fw = w / c.w
      const fh = h / c.h
      const ox = c.x * fw
      const oy = c.y * fh
      for (let y = 0; y < ch; y++)
        for (let x = 0; x < cw; x++) {
          const a = maskAlpha(m, ox + (x + 0.5) * TINT_STEP, oy + (y + 0.5) * TINT_STEP, fw, fh)
          const k = (y * cw + x) * 4
          img.data[k] = 255
          img.data[k + 1] = 48
          img.data[k + 2] = 48
          img.data[k + 3] = Math.round(a * 115)
        }
      ctx.putImageData(img, 0, 0)
    })
  }

  protected start(e: PointerEvent, handle: Handle) {
    const index = this.develop.selectedMask()
    const mask = this.develop.activeMask()
    if (e.button !== 0 || index === null || !mask) return
    e.preventDefault()
    e.stopPropagation()
    const target = e.target as SVGElement
    target.setPointerCapture(e.pointerId)
    const p = this.local(e)
    this.drag.set({ handle, index, mask, x: p.x, y: p.y })
    this.develop.updateMask(index, {}, 'start')

    const move = (ev: PointerEvent) => {
      const d = this.drag()
      if (!d) return
      this.develop.updateMask(d.index, this.patch(d, this.local(ev), ev.shiftKey), 'move')
    }
    const up = (ev: PointerEvent) => {
      target.removeEventListener('pointermove', move)
      target.removeEventListener('pointerup', up)
      target.removeEventListener('pointercancel', up)
      const d = this.drag()
      this.drag.set(null)
      if (d) this.develop.updateMask(d.index, this.patch(d, this.local(ev), ev.shiftKey), 'end', 'Move mask')
    }
    target.addEventListener('pointermove', move)
    target.addEventListener('pointerup', up)
    target.addEventListener('pointercancel', up)
  }

  /** The pointer in box px. */
  private local(e: PointerEvent) {
    const r = (e.target as Element).closest('svg')!.getBoundingClientRect()
    return { x: e.clientX - r.left, y: e.clientY - r.top }
  }

  /** What a handle dragged from d to p does to the mask (from its state when the drag began). */
  private patch(d: Drag, p: { x: number; y: number }, shift: boolean): Partial<Mask> {
    const m = d.mask
    const c = this.crop()
    const dx = p.x - d.x
    const dy = p.y - d.y
    const shifted = (fx = 0, fy = 0) => {
      const b = this.toBox(fx, fy)
      return this.toFrame(b.x + dx, b.y + dy)
    }
    if (m.kind === 'radial') {
      const center = this.toBox(m.cx ?? 0.5, m.cy ?? 0.5)
      const t = ((m.rotation ?? 0) * Math.PI) / 180
      const vx = p.x - center.x
      const vy = p.y - center.y
      switch (d.handle) {
        case 'center': {
          const n = shifted(m.cx ?? 0.5, m.cy ?? 0.5)
          return { cx: n.x, cy: n.y }
        }
        case 'u': {
          // Distance along the ellipse's own axis; Shift keeps it round (on screen).
          const r = Math.max(4, Math.abs(vx * Math.cos(t) + vy * Math.sin(t)))
          const rx = (r / this.w()) * c.w
          return shift ? { rx, ry: (r / this.h()) * c.h } : { rx }
        }
        case 'v': {
          const r = Math.max(4, Math.abs(-vx * Math.sin(t) + vy * Math.cos(t)))
          const ry = (r / this.h()) * c.h
          return shift ? { ry, rx: (r / this.w()) * c.w } : { ry }
        }
        case 'rotate': {
          let deg = (Math.atan2(vx, -vy) * 180) / Math.PI
          if (shift) deg = Math.round(deg / 15) * 15
          return { rotation: Math.round(deg * 10) / 10 }
        }
      }
      return {}
    }
    switch (d.handle) {
      case 'start': {
        const n = shifted(m.x1 ?? 0.5, m.y1 ?? 0)
        return { x1: n.x, y1: n.y }
      }
      case 'end': {
        const n = shifted(m.x2 ?? 0.5, m.y2 ?? 0.5)
        return { x2: n.x, y2: n.y }
      }
      default: {
        const a = shifted(m.x1 ?? 0.5, m.y1 ?? 0)
        const b = shifted(m.x2 ?? 0.5, m.y2 ?? 0.5)
        return { x1: a.x, y1: a.y, x2: b.x, y2: b.y }
      }
    }
  }
}
