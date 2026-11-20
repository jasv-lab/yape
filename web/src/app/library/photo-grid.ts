import {
  afterNextRender,
  afterRenderEffect,
  ChangeDetectionStrategy,
  Component,
  computed,
  DestroyRef,
  effect,
  ElementRef,
  inject,
  input,
  output,
  signal,
  untracked,
  viewChild,
} from '@angular/core'
import { Library, Photo } from './library'

const GAP = 4
/** Rows rendered above and below the visible ones, so a quick scroll doesn't show empty cells. */
const OVERSCAN = 3
/** Wheel distance per size step: one mouse-wheel notch (~100), or a short trackpad pinch. */
const WHEEL_STEP = 40

/**
 * The library grid (docs/ui.md §2): virtualized — only the rows on screen (plus a few) exist in the DOM,
 * so a folder of 20,000 photos scrolls like one of 20. Square cells, each photo letterboxed on the neutral
 * canvas. Selection: click, Ctrl+click toggles, Shift+click / Shift+arrows extend; Ctrl+A all; Esc none.
 * Ctrl+wheel (or a trackpad pinch) changes the thumbnail size, keeping the photo under the cursor in place.
 */
@Component({
  selector: 'y-photo-grid',
  changeDetection: ChangeDetectionStrategy.OnPush,
  host: {
    class: 'relative block min-h-0 flex-1 overflow-y-auto outline-none',
    tabindex: '0',
    role: 'grid',
    '[attr.aria-rowcount]': 'rowCount()',
    '(scroll)': 'scrollTop.set($any($event.target).scrollTop)',
    '(keydown)': 'onKey($event)',
    '(wheel)': 'onWheel($event)',
  },
  template: `
    <div class="relative" [style.height.px]="totalHeight()">
      @for (cell of cells(); track cell.photo.id) {
        <div
          class="cell"
          role="gridcell"
          [class.selected]="selected().has(cell.photo.id)"
          [class.focused]="cell.index === focus()"
          [style.transform]="'translate(' + cell.x + 'px,' + cell.y + 'px)'"
          [style.width.px]="layout().cell"
          [style.height.px]="layout().cell"
          [title]="cell.photo.name"
          (mousedown)="onClick($event, cell.index)"
          (dblclick)="open.emit(cell.photo)"
        >
          <img
            [src]="library.thumbUrl(cell.photo, thumbRes())"
            [alt]="cell.photo.name"
            decoding="async"
            draggable="false"
          />
        </div>
      }
    </div>
  `,
  styles: `
    .cell {
      position: absolute;
      top: 0;
      left: 0;
      display: flex;
      align-items: center;
      justify-content: center;
      padding: 6px;
      border-radius: 4px;
      background: color-mix(in srgb, var(--canvas) 85%, black);
      contain: strict;
    }
    .cell:hover {
      background: color-mix(in srgb, var(--canvas) 80%, white);
    }
    .cell.selected {
      background: color-mix(in srgb, var(--canvas) 70%, white);
      box-shadow: inset 0 0 0 2px var(--accent);
    }
    /* The keyboard cursor, only while the grid has focus (not a stray ring on the first photo). */
    :host(:focus) .cell.focused {
      outline: 1px solid var(--fg-muted);
      outline-offset: 1px;
    }
    img {
      max-width: 100%;
      max-height: 100%;
      object-fit: contain;
      /* no flash of a broken-image icon while the thumbnail renders */
      color: transparent;
    }
  `,
})
export class PhotoGrid {
  protected readonly library = inject(Library)
  private readonly host = inject<ElementRef<HTMLElement>>(ElementRef)

  readonly photos = input.required<Photo[]>()
  /** Requested cell size in CSS px; the real one stretches a little so the row fills the width. */
  readonly size = input(180)
  readonly open = output<Photo>()
  /** Ctrl+wheel: one step larger (1) or smaller (-1). The parent owns the size. */
  readonly zoom = output<1 | -1>()

  protected readonly scrollTop = signal(0)
  private readonly width = signal(0)
  private readonly height = signal(0)

  readonly selected = signal(new Set<number>())
  readonly focus = signal(0)
  private anchor = 0
  private wheel = 0
  /** The photo that was under the cursor when the size changed, and where (px from the grid's top). */
  private zoomAnchor: { index: number; y: number } | null = null

  protected readonly layout = computed(() => {
    const w = Math.max(0, this.width() - GAP * 2)
    const cols = Math.max(1, Math.floor((w + GAP) / (this.size() + GAP)))
    const cell = cols > 0 ? Math.floor((w - GAP * (cols - 1)) / cols) : this.size()
    return { cols, cell, row: cell + GAP }
  })
  protected readonly rowCount = computed(() => Math.ceil(this.photos().length / this.layout().cols))
  protected readonly totalHeight = computed(() => this.rowCount() * this.layout().row + GAP * 2)
  /** 480 px thumbnails while they're sharp at this cell size and pixel density, else 1600. */
  protected readonly thumbRes = computed(() => (this.layout().cell * devicePixelRatio <= 520 ? 480 : 1600))

  protected readonly cells = computed(() => {
    const { cols, cell, row } = this.layout()
    const photos = this.photos()
    const first = Math.max(0, Math.floor(this.scrollTop() / row) - OVERSCAN)
    const last = Math.min(this.rowCount(), Math.ceil((this.scrollTop() + this.height()) / row) + OVERSCAN)
    const out: { photo: Photo; index: number; x: number; y: number }[] = []
    for (let r = first; r < last; r++)
      for (let c = 0; c < cols; c++) {
        const index = r * cols + c
        if (index >= photos.length) break
        out.push({ photo: photos[index], index, x: GAP + c * (cell + GAP), y: GAP + r * row })
      }
    return out
  })

  constructor() {
    const observer = new ResizeObserver(([entry]) => {
      this.width.set(entry.contentRect.width)
      this.height.set(entry.contentRect.height)
    })
    afterNextRender(() => {
      // Measured right away too: the observer's first report waits for the next frame, which a hidden
      // window doesn't draw.
      const el = this.host.nativeElement
      this.width.set(el.clientWidth)
      this.height.set(el.clientHeight)
      observer.observe(el)
    })
    inject(DestroyRef).onDestroy(() => observer.disconnect())

    // After a resize from Ctrl+wheel: scroll so the photo that was under the cursor still is. After render,
    // so the grid already has its new height (scrollTop would be clamped to the old one).
    afterRenderEffect(() => {
      const { cols, row } = this.layout()
      const anchor = this.zoomAnchor
      if (!anchor) return
      this.zoomAnchor = null
      const el = this.host.nativeElement
      el.scrollTop = Math.max(0, GAP + Math.floor(anchor.index / cols) * row + row / 2 - anchor.y)
    })

    // A different set of photos (another folder): start at the top with nothing selected.
    effect(() => {
      this.photos()
      untracked(() => {
        this.selected.set(new Set())
        this.focus.set(0)
        this.anchor = 0
        this.host.nativeElement.scrollTop = 0
      })
    })
  }

  protected onClick(e: MouseEvent, index: number) {
    if (e.button !== 0) return
    this.host.nativeElement.focus({ preventScroll: true })
    if (e.shiftKey) this.selectRange(this.anchor, index, e.ctrlKey)
    else if (e.ctrlKey || e.metaKey) {
      const id = this.photos()[index].id
      this.selected.update((s) => {
        const next = new Set(s)
        if (!next.delete(id)) next.add(id)
        return next
      })
      this.anchor = index
    } else {
      this.selected.set(new Set([this.photos()[index].id]))
      this.anchor = index
    }
    this.focus.set(index)
  }

  protected onKey(e: KeyboardEvent) {
    const count = this.photos().length
    if (!count) return
    const { cols } = this.layout()
    const page = Math.max(1, Math.floor(this.height() / this.layout().row)) * cols
    const moves: Record<string, number> = {
      ArrowLeft: -1,
      ArrowRight: 1,
      ArrowUp: -cols,
      ArrowDown: cols,
      PageUp: -page,
      PageDown: page,
    }
    if ((e.ctrlKey || e.metaKey) && e.key.toLowerCase() === 'a') {
      e.preventDefault()
      this.selected.set(new Set(this.photos().map((p) => p.id)))
      return
    }
    if (e.key === 'Escape' && this.selected().size) {
      e.preventDefault()
      this.selected.set(new Set())
      return
    }
    let target: number | null = null
    if (e.key in moves) target = this.focus() + moves[e.key]
    else if (e.key === 'Home') target = 0
    else if (e.key === 'End') target = count - 1
    if (target === null) return
    e.preventDefault()
    target = Math.max(0, Math.min(count - 1, target))
    if (e.shiftKey) this.selectRange(this.anchor, target, false)
    else {
      this.selected.set(new Set([this.photos()[target].id]))
      this.anchor = target
    }
    this.focus.set(target)
    this.reveal(target)
  }

  protected onWheel(e: WheelEvent) {
    // Ctrl+wheel would zoom the whole page (WebView2 / Chromium); here it sizes the thumbnails instead.
    if (!e.ctrlKey && !e.metaKey) return
    e.preventDefault()
    this.wheel += e.deltaY
    if (Math.abs(this.wheel) < WHEEL_STEP) return
    const step = this.wheel < 0 ? 1 : -1 // wheel up / pinch out: larger
    this.wheel = 0
    const el = this.host.nativeElement
    const rect = el.getBoundingClientRect()
    const { cols, cell, row } = this.layout()
    const y = e.clientY - rect.top
    const r = Math.max(0, Math.floor((el.scrollTop + y - GAP) / row))
    const c = Math.min(cols - 1, Math.max(0, Math.floor((e.clientX - rect.left - GAP) / (cell + GAP))))
    this.zoomAnchor = { index: Math.min(this.photos().length - 1, r * cols + c), y }
    this.zoom.emit(step)
  }

  private selectRange(from: number, to: number, add: boolean) {
    const [a, b] = from < to ? [from, to] : [to, from]
    const ids = this.photos()
      .slice(a, b + 1)
      .map((p) => p.id)
    this.selected.update((s) => new Set(add ? [...s, ...ids] : ids))
  }

  /** Scrolls just enough to show the cell (keyboard navigation). */
  private reveal(index: number) {
    const el = this.host.nativeElement
    const { cols, row } = this.layout()
    const top = Math.floor(index / cols) * row
    if (top < el.scrollTop) el.scrollTop = top
    else if (top + row + GAP * 2 > el.scrollTop + el.clientHeight)
      el.scrollTop = top + row + GAP * 2 - el.clientHeight
  }
}
