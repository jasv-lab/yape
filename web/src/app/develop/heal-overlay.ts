import { ChangeDetectionStrategy, Component, computed, inject, input, signal } from '@angular/core'
import { Develop, HealFrame, HealSpot, spotPoints } from './develop'

type Handle = 'move' | 'size' | 'source'

interface Drag {
  handle: Handle
  index: number
  spot: HealSpot
  /** Pointer position at the start, in box px. */
  x: number
  y: number
  moved: boolean
}

/** A spot as drawn: its first point and radius in box px, and for a stroke the SVG path through its points. */
interface Placed {
  x: number
  y: number
  r: number
  d: string | null
  clone: boolean
}

/** Smallest circle drawn (and grabbed), in CSS px: a speck at fit zoom can be a pixel across. */
const MIN_R = 4

let nextId = 0

function pathOf(pts: { x: number; y: number }[]) {
  return 'M' + pts.map((p) => `${p.x.toFixed(1)} ${p.y.toFixed(1)}`).join(' L')
}

/**
 * Healed spots over the photo (docs/ui.md §4, *Spot heal*): a thin ring per spot — an outline for a brush stroke,
 * blue for a clone — the selected one with a dot on its edge to resize and its source (dashed: where the patch is
 * copied from) joined to it; found specks waiting to be added as dashed yellow rings; while painting, the stroke so
 * far, and the brush's size at the pointer. Lives in the photo box like the mask overlay; spots are kept in the photo
 * as shot, so everything goes through HealFrame (turns, straightening, crop).
 *
 * Click a ring to pick it, drag it to move, drag its dot to resize, drag the dashed one to copy from elsewhere.
 * A click or a drag anywhere else on the photo (the photo view's) adds a spot or a stroke.
 */
@Component({
  selector: 'y-heal-overlay',
  changeDetection: ChangeDetectionStrategy.OnPush,
  host: { class: 'pointer-events-none absolute inset-0 z-[3]' },
  template: `
    <svg class="absolute inset-0 h-full w-full overflow-visible" [attr.viewBox]="'0 0 ' + w() + ' ' + h()">
      @for (p of proposed(); track $index) {
        <circle class="proposal" [attr.cx]="p.x" [attr.cy]="p.y" [attr.r]="p.r" />
      }
      @for (s of shapes(); track $index; let i = $index) {
        @if (s.d) {
          <mask [attr.id]="uid + '-' + i" maskUnits="userSpaceOnUse">
            <rect x="-10000" y="-10000" width="20000" height="20000" fill="white" />
            <path class="cut" [attr.d]="s.d" [attr.stroke-width]="s.r * 2 - 1.25" />
          </mask>
          <path
            class="outline"
            [class.on]="s.selected"
            [class.clone]="s.clone"
            [attr.d]="s.d"
            [attr.stroke-width]="s.r * 2 + (s.selected ? 2 : 1.25)"
            [attr.mask]="'url(#' + uid + '-' + i + ')'"
          />
          <path
            class="hit"
            [attr.d]="s.d"
            [attr.stroke-width]="s.r * 2"
            (pointerdown)="start($event, i, 'move')"
            (click)="$event.stopPropagation()"
            (mousedown)="$event.stopPropagation()"
          >
            <title>Drag to move · Delete removes it</title>
          </path>
        } @else {
          <circle
            class="spot"
            [class.on]="s.selected"
            [class.clone]="s.clone"
            [attr.cx]="s.x"
            [attr.cy]="s.y"
            [attr.r]="s.r"
            (pointerdown)="start($event, i, 'move')"
            (click)="$event.stopPropagation()"
            (mousedown)="$event.stopPropagation()"
          >
            <title>Drag to move · Delete removes it</title>
          </circle>
        }
      }
      @if (selected(); as s) {
        <line class="link" [attr.x1]="s.x" [attr.y1]="s.y" [attr.x2]="s.x + s.ox" [attr.y2]="s.y + s.oy" />
        <g [attr.transform]="'translate(' + s.ox + ' ' + s.oy + ')'">
          @if (s.d) {
            <path
              class="source-band"
              [attr.d]="s.d"
              [attr.stroke-width]="s.r * 2"
              (pointerdown)="start($event, s.index, 'source')"
              (click)="$event.stopPropagation()"
              (mousedown)="$event.stopPropagation()"
            >
              <title>Copied from here: drag to choose another patch</title>
            </path>
          } @else {
            <circle
              class="source"
              [attr.cx]="s.x"
              [attr.cy]="s.y"
              [attr.r]="s.r"
              (pointerdown)="start($event, s.index, 'source')"
              (click)="$event.stopPropagation()"
              (mousedown)="$event.stopPropagation()"
            >
              <title>Copied from here: drag to choose another patch</title>
            </circle>
          }
        </g>
        <circle
          class="handle"
          [attr.cx]="s.x + s.r * 0.7071"
          [attr.cy]="s.y + s.r * 0.7071"
          r="4.5"
          (pointerdown)="start($event, s.index, 'size')"
          (click)="$event.stopPropagation()"
          (mousedown)="$event.stopPropagation()"
        >
          <title>Drag to resize · [ and ] too</title>
        </circle>
      }
      @if (draftShape(); as d) {
        <path class="draft" [class.clone]="clone()" [attr.d]="d.d" [attr.stroke-width]="d.r * 2" />
      }
      @if (brushRing(); as b) {
        <circle class="brush" [class.clone]="clone()" [attr.cx]="b.x" [attr.cy]="b.y" [attr.r]="b.r" />
      }
    </svg>
  `,
  styles: `
    circle,
    line {
      vector-effect: non-scaling-stroke;
    }
    path {
      fill: none;
      stroke-linecap: round;
      stroke-linejoin: round;
    }
    .spot {
      pointer-events: all;
      cursor: move;
      fill: transparent;
      stroke: white;
      stroke-width: 1.25;
      stroke-opacity: 0.75;
      filter: drop-shadow(0 0 1px rgb(0 0 0 / 0.9));
    }
    .spot.on {
      stroke: var(--accent);
      stroke-opacity: 1;
      stroke-width: 2;
    }
    .spot.clone,
    .outline.clone {
      stroke: #7dd3fc;
    }
    .outline {
      stroke: white;
      stroke-opacity: 0.8;
      filter: drop-shadow(0 0 1px rgb(0 0 0 / 0.9));
    }
    .outline.on {
      stroke: var(--accent);
      stroke-opacity: 1;
    }
    .cut {
      stroke: black;
    }
    .hit {
      pointer-events: stroke;
      cursor: move;
      stroke: transparent;
    }
    .source {
      pointer-events: all;
      cursor: move;
      fill: transparent;
      stroke: white;
      stroke-width: 1.25;
      stroke-dasharray: 3 3;
      filter: drop-shadow(0 0 1px rgb(0 0 0 / 0.9));
    }
    .source-band {
      pointer-events: stroke;
      cursor: move;
      stroke: white;
      stroke-opacity: 0.18;
    }
    .link {
      stroke: white;
      stroke-opacity: 0.6;
      stroke-width: 1;
      stroke-dasharray: 2 3;
    }
    .handle {
      pointer-events: all;
      cursor: nwse-resize;
      fill: var(--accent);
      stroke: white;
      stroke-width: 1.5;
    }
    .proposal {
      fill: transparent;
      stroke: #f5d90a;
      stroke-width: 1;
      stroke-dasharray: 3 2;
      stroke-opacity: 0.9;
    }
    .draft {
      stroke: white;
      stroke-opacity: 0.3;
    }
    .draft.clone {
      stroke: #7dd3fc;
    }
    .brush {
      fill: transparent;
      stroke: white;
      stroke-width: 1;
      stroke-opacity: 0.8;
      filter: drop-shadow(0 0 1px rgb(0 0 0 / 0.9));
    }
    .brush.clone {
      stroke: #7dd3fc;
    }
  `,
})
export class HealOverlay {
  private readonly develop = inject(Develop)

  /** The photo box, in CSS px. */
  readonly w = input.required<number>()
  readonly h = input.required<number>()
  /** The stroke being painted, in box px (the photo view tracks the pointer); null when not painting. */
  readonly draft = input<{ x: number; y: number }[] | null>(null)
  /** Where the pointer is over the photo (box px) while the heal tool is on: the brush's size is drawn there. */
  readonly cursor = input<{ x: number; y: number } | null>(null)

  protected readonly uid = `heal-${nextId++}`
  private readonly drag = signal<Drag | null>(null)

  private readonly frame = computed(() => new HealFrame(this.develop.recipe(), this.w(), this.h()))
  protected readonly clone = computed(() => this.develop.brush() === 'clone')

  private place(s: HealSpot): Placed {
    const f = this.frame()
    const pts = spotPoints(s).map(([u, v]) => f.toBox(u, v))
    const r = Math.max(MIN_R, s.r * f.scale)
    return { x: pts[0].x, y: pts[0].y, r, d: pts.length > 1 ? pathOf(pts) : null, clone: s.mode === 'clone' }
  }

  protected readonly shapes = computed(() => {
    const sel = this.develop.selectedSpot()
    return this.develop.spots().map((s, i) => ({ ...this.place(s), selected: i === sel }))
  })

  protected readonly proposed = computed(() => (this.develop.proposals() ?? []).map((s) => this.place(s)))

  /** The selected spot and where its patch comes from (picked at render time when it has no source yet). */
  protected readonly selected = computed(() => {
    const i = this.develop.selectedSpot()
    const s = i === null ? null : this.develop.spots()[i]
    if (!s || i === null) return null
    const p = this.place(s)
    const f = this.frame()
    const o = s.dx !== undefined && s.dy !== undefined ? f.vecToBox(s.dx, s.dy) : null
    if (!o) return null
    return { index: i, ...p, ox: o.x, oy: o.y }
  })

  private readonly brushR = computed(() => Math.max(MIN_R, this.develop.spotSize() * this.frame().scale))

  protected readonly draftShape = computed(() => {
    const d = this.draft()
    return d && d.length > 1 ? { d: pathOf(d), r: this.brushR() } : null
  })

  protected readonly brushRing = computed(() => {
    const c = this.cursor()
    return c && !this.drag() ? { ...c, r: this.brushR() } : null
  })

  protected start(e: PointerEvent, index: number, handle: Handle) {
    if (e.button !== 0) return
    e.preventDefault()
    e.stopPropagation()
    const spot = this.develop.spots()[index]
    if (!spot) return
    this.develop.selectedSpot.set(index)
    const target = e.target as SVGElement
    target.setPointerCapture(e.pointerId)
    const p = this.local(e)
    this.drag.set({ handle, index, spot, x: p.x, y: p.y, moved: false })

    const move = (ev: PointerEvent) => {
      const d = this.drag()
      if (!d) return
      const q = this.local(ev)
      if (!d.moved) {
        if (Math.abs(q.x - d.x) + Math.abs(q.y - d.y) < 3) return
        d.moved = true
        this.develop.updateSpot(d.index, {}, 'start')
      }
      this.develop.updateSpot(d.index, this.patch(d, q), 'move')
    }
    const up = (ev: PointerEvent) => {
      target.removeEventListener('pointermove', move)
      target.removeEventListener('pointerup', up)
      target.removeEventListener('pointercancel', up)
      const d = this.drag()
      this.drag.set(null)
      if (d?.moved) {
        const label = { move: 'Move spot', size: 'Resize spot', source: 'Spot source' }[d.handle]
        this.develop.updateSpot(d.index, this.patch(d, this.local(ev)), 'end', label)
      }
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

  /** What dragging a handle from d to p does to the spot (from its state when the drag began). */
  private patch(d: Drag, p: { x: number; y: number }): Partial<HealSpot> {
    const f = this.frame()
    const s = d.spot
    const c = f.toBox(s.x, s.y)
    switch (d.handle) {
      case 'move': {
        // Every point of a stroke by the same amount on screen.
        const moved = (u: number, v: number): [number, number] => {
          const b = f.toBox(u, v)
          const n = f.fromBox(b.x + p.x - d.x, b.y + p.y - d.y)
          return [Math.min(1, Math.max(0, n.u)), Math.min(1, Math.max(0, n.v))]
        }
        const [x, y] = moved(s.x, s.y)
        const out: Partial<HealSpot> = { x, y }
        if (s.path) {
          const path: number[] = []
          for (let i = 0; i + 1 < s.path.length; i += 2) path.push(...moved(s.path[i], s.path[i + 1]))
          out.path = path
        }
        return out
      }
      case 'size': {
        const r = Math.max(1.5, Math.hypot(p.x - c.x, p.y - c.y))
        return { r: Math.min(0.1, Math.max(0.0005, r / f.scale)) }
      }
      case 'source': {
        // From where the source was (or, with none yet, from the spot's centre).
        const o = s.dx !== undefined && s.dy !== undefined ? f.vecToBox(s.dx, s.dy) : { x: 0, y: 0 }
        const v = f.vecFromBox(o.x + p.x - d.x, o.y + p.y - d.y)
        return { dx: v.dx, dy: v.dy }
      }
    }
  }
}
