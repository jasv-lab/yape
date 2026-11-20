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
} from '@angular/core'
import { HINT_TEXT } from '../culling/marks-badges'
import { Icon } from '../ui/icon'
import { Claude } from '../core/claude'
import { Library, Photo } from './library'

const GAP = 4
/** Rows rendered above and below the visible ones, so a quick scroll doesn't show empty cells. */
const OVERSCAN = 3
/** Wheel distance per size step: one mouse-wheel notch (~100), or a short trackpad pinch. */
const WHEEL_STEP = 40

/**
 * The library grid (docs/ui.md §2): virtualized — only the rows on screen (plus a few) exist in the DOM,
 * so a folder of 20,000 photos scrolls like one of 20. Square cells, each photo letterboxed on the neutral
 * canvas, with its marks and hints as small overlays. Selection: click, Ctrl+click toggles, Shift+click /
 * Shift+arrows extend; Ctrl+A all; Esc none. Enter or double-click opens.
 * Ctrl+wheel (or a trackpad pinch) changes the thumbnail size, keeping the photo under the cursor in place.
 *
 * Focus and selection are kept by photo id, so marking a photo (which may hide it behind a filter) or a
 * rescan keeps your place; switching folders (`viewKey`) starts over at the top.
 */
@Component({
  selector: 'y-photo-grid',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [Icon],
  host: {
    class: 'relative block min-h-0 flex-1 overflow-y-auto focus-container',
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
        @let p = cell.photo;
        <div
          class="cell"
          role="gridcell"
          [class.selected]="selected().has(p.id)"
          [class.focused]="p.id === focusId()"
          [class.rejected]="p.flag < 0"
          [style.transform]="'translate(' + cell.x + 'px,' + cell.y + 'px)'"
          [style.width.px]="layout().cell"
          [style.height.px]="layout().cell"
          [title]="tooltip(p)"
          (mousedown)="onClick($event, cell.index)"
          (dblclick)="open.emit(p)"
        >
          <img [src]="library.thumbUrl(p, thumbRes())" [alt]="p.name" decoding="async" draggable="false" />

          @if (p.flag !== 0 || p.label || touchedBy(p)) {
            <div class="marks top">
              @if (p.flag > 0) {
                <span class="pill pill-sm pill-icon pill-pick" title="Picked"
                  ><y-icon name="flag" [size]="11"
                /></span>
              } @else if (p.flag < 0) {
                <span class="pill pill-sm pill-icon pill-reject" title="Rejected"
                  ><y-icon name="x" [size]="11"
                /></span>
              }
              <span class="flex-1"></span>
              @if (touchedBy(p); as change) {
                <!-- Re-created per change, so a new change by Claude flashes it again. -->
                @for (c of [change]; track c) {
                  <span
                    class="pill pill-sm pill-icon claude-mark"
                    [class.fresh]="claude.isFresh(c)"
                    [title]="
                      (isCover(p) ? 'Claude changed frames of this burst' : 'Changed by Claude') +
                      (claude.changeLabel(c) ? ': ' + claude.changeLabel(c) : '')
                    "
                    ><y-icon name="ai" [size]="11"
                  /></span>
                }
              }
              @if (p.label) {
                <span
                  class="pill pill-sm pill-icon label"
                  [attr.data-label]="p.label"
                  [title]="p.label + ' label'"
                ></span>
              }
            </div>
          }
          @if (p.rating || p.hints.length || isCover(p) || p.recipeHash) {
            <div class="marks bottom">
              @if (p.rating) {
                <span class="pill pill-sm pill-stars" [title]="p.rating + ' stars'">{{
                  '★'.repeat(p.rating)
                }}</span>
              }
              @for (h of p.hints; track h) {
                <span class="pill pill-sm pill-warn" [title]="hintText[h]">{{ h }}</span>
              }
              <span class="flex-1"></span>
              @if (p.recipeHash) {
                <span class="pill pill-sm pill-icon" title="Edited"><y-icon name="smart" [size]="10" /></span>
              }
              @if (isCover(p)) {
                <span
                  class="pill pill-sm"
                  [title]="'Burst of ' + p.burst!.size + ' — S expands, Enter shows them side by side'"
                >
                  <y-icon name="collection" [size]="11" />{{ p.burst!.size }}
                </span>
              }
            </div>
          }
        </div>
      }
    </div>
  `,
  styles: `
    /* Touched by Claude (docs/ui.md §7): a sparkle — a shape, so it can't pass for the blue label — that
       flashes with a halo once when the change arrives. */
    .claude-mark {
      color: var(--accent);
    }
    .claude-mark.fresh {
      animation: claude-touch 2.4s ease-out;
    }
    @keyframes claude-touch {
      0%,
      30% {
        transform: scale(1.35);
        box-shadow: 0 0 0 4px color-mix(in srgb, var(--accent) 45%, transparent);
      }
    }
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
    .cell.rejected img {
      opacity: 0.3;
    }
    img {
      max-width: 100%;
      max-height: 100%;
      object-fit: contain;
      /* no flash of a broken-image icon while the thumbnail renders */
      color: transparent;
    }
    .marks {
      position: absolute;
      left: 6px;
      right: 6px;
      display: flex;
      align-items: center;
      gap: 4px;
      pointer-events: none;
      font-size: 10.5px;
      line-height: 1;
    }
    .marks.top {
      top: 6px;
    }
    .marks.bottom {
      bottom: 6px;
    }
    .label {
      width: 14px;
      height: 14px;
      box-shadow: 0 0 0 1.5px rgb(255 255 255 / 0.85);
    }
    .label[data-label='Red'] {
      background: #e5484d;
    }
    .label[data-label='Yellow'] {
      background: #f5d90a;
    }
    .label[data-label='Green'] {
      background: #46a758;
    }
    .label[data-label='Blue'] {
      background: #3e63dd;
    }
    .label[data-label='Purple'] {
      background: #8e4ec6;
    }
  `,
})
export class PhotoGrid {
  protected readonly library = inject(Library)
  protected readonly claude = inject(Claude)
  /** Burst id → Claude's latest change to any of its frames, so a collapsed burst's cover shows it too. */
  private readonly burstTouched = computed(() => {
    const touched = this.claude.touched()
    const bursts = new Map<number, number>()
    if (!touched.size) return bursts
    for (const p of this.library.filtered()) {
      const change = p.burst && touched.get(p.id)
      if (change && change > (bursts.get(p.burst!.id) ?? 0)) bursts.set(p.burst!.id, change)
    }
    return bursts
  })
  private readonly host = inject<ElementRef<HTMLElement>>(ElementRef)

  readonly photos = input.required<Photo[]>()
  /** Changes when the user switches to another folder: selection and scroll start over. */
  readonly viewKey = input('')
  /** Requested cell size in CSS px; the real one stretches a little so the row fills the width. */
  readonly size = input(180)
  readonly open = output<Photo>()
  /** Ctrl+wheel: one step larger (1) or smaller (-1). The parent owns the size. */
  readonly zoom = output<1 | -1>()

  protected readonly hintText = HINT_TEXT

  protected readonly scrollTop = signal(0)
  private readonly width = signal(0)
  private readonly height = signal(0)

  readonly selected = signal(new Set<number>())
  readonly focusId = signal<number | null>(null)
  protected readonly expanded = this.library.expandedBursts
  /** Index of the focused photo in the list (it may have moved, or gone: then the one now in its place). */
  readonly focusIndex = computed(() => {
    const id = this.focusId()
    const i = id === null ? -1 : this.photos().findIndex((p) => p.id === id)
    return i < 0 ? Math.min(this.lastIndex, Math.max(0, this.photos().length - 1)) : i
  })
  readonly focused = computed(() => this.photos()[this.focusIndex()] ?? null)
  private lastIndex = 0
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

    // Another folder: start at the top with nothing selected.
    effect(() => {
      this.viewKey()
      untracked(() => {
        this.selected.set(new Set())
        this.focusId.set(null)
        this.lastIndex = 0
        this.anchor = 0
        this.host.nativeElement.scrollTop = 0
      })
    })

    // The list changed under us (a mark hid a photo behind a filter, a rescan): drop selected photos that
    // are gone, and remember where the focus is for when its photo disappears.
    effect(() => {
      const ids = new Set(this.photos().map((p) => p.id))
      untracked(() => {
        const sel = this.selected()
        if ([...sel].some((id) => !ids.has(id)))
          this.selected.set(new Set([...sel].filter((id) => ids.has(id))))
        const focus = this.focusId()
        if (focus !== null && !ids.has(focus)) {
          const next = this.photos()[Math.min(this.lastIndex, this.photos().length - 1)]
          this.focusId.set(next?.id ?? null)
          if (next && sel.has(focus)) this.selected.set(new Set([next.id]))
        }
      })
    })
    effect(() => (this.lastIndex = this.focusIndex()))
  }

  /** The photos culling keys act on: the selection, or else the focused photo. */
  targetIds(): number[] {
    const sel = this.selected()
    if (sel.size) return [...sel]
    const f = this.focused()
    return f ? [f.id] : []
  }

  /** Moves focus (and a single selection) to the photo at this index, scrolling it into view. */
  focusAt(index: number, extend = false) {
    const photos = this.photos()
    if (!photos.length) return
    const target = Math.max(0, Math.min(photos.length - 1, index))
    if (extend) this.selectRange(this.anchor, target, false)
    else {
      this.selected.set(new Set([photos[target].id]))
      this.anchor = target
    }
    this.focusId.set(photos[target].id)
    this.reveal(target)
  }

  focusPhoto(id: number) {
    const i = this.photos().findIndex((p) => p.id === id)
    if (i >= 0) this.focusAt(i)
  }

  /** Auto-advance after a mark. */
  advance() {
    this.focusAt(this.focusIndex() + 1)
  }

  /** The change of Claude's to mark this tile with (a cover stands for its whole burst). */
  protected touchedBy(p: Photo): number | undefined {
    return this.isCover(p) ? this.burstTouched().get(p.burst!.id) : this.claude.touched().get(p.id)
  }

  /** A collapsed burst's cover, standing in for its frames (not while a filter shows every frame). */
  protected isCover(p: Photo): boolean {
    return !!p.burst && !this.library.filtering() && !this.expanded().has(p.burst.id)
  }

  focusGrid() {
    this.host.nativeElement.focus({ preventScroll: true })
  }

  protected tooltip(p: Photo): string {
    return [p.name, p.takenAt?.replace('T', ' '), p.camera].filter(Boolean).join(' · ')
  }

  protected onClick(e: MouseEvent, index: number) {
    if (e.button !== 0) return
    this.focusGrid()
    const id = this.photos()[index].id
    if (e.shiftKey) this.selectRange(this.anchor, index, e.ctrlKey)
    else if (e.ctrlKey || e.metaKey) {
      this.selected.update((s) => {
        const next = new Set(s)
        if (!next.delete(id)) next.add(id)
        return next
      })
      this.anchor = index
    } else {
      this.selected.set(new Set([id]))
      this.anchor = index
    }
    this.focusId.set(id)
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
    if (e.key === 'Enter' && this.focused()) {
      e.preventDefault()
      this.open.emit(this.focused()!)
      return
    }
    let target: number | null = null
    if (e.key in moves) target = this.focusIndex() + moves[e.key]
    else if (e.key === 'Home') target = 0
    else if (e.key === 'End') target = count - 1
    if (target === null || e.ctrlKey || e.altKey) return
    e.preventDefault()
    this.focusAt(target, e.shiftKey)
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
