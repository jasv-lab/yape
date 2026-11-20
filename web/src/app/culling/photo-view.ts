import {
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
import { UiState } from '../core/ui-state'
import { Library, Photo } from '../library/library'
import { exifLine } from '../library/photo-text'
import { Icon } from '../ui/icon'
import { Develop } from '../develop/develop'
import { EditPanel } from '../develop/edit-panel'
import { MarksBadges } from './marks-badges'

/** Frames either side of the current one kept in the filmstrip (and preloaded nearest first). */
const STRIP = 40

/**
 * One photo, as large as the window allows (docs/ui.md §2 "Photo view"): fit by default, Space or a click
 * for 100 % at that spot (drag to pan), ←/→ through the photos, Esc back to the grid. The 1600 px
 * thumbnail shows at once; 100 % loads the full image. The next and previous photos are preloaded, so
 * culling at the speed of your finger doesn't wait for the disk.
 */
@Component({
  selector: 'y-photo-view',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [Icon, MarksBadges, EditPanel],
  host: {
    class: 'absolute inset-0 z-10 flex flex-col bg-canvas focus-container',
    tabindex: '0',
    '(keydown)': 'onKey($event)',
    '(keyup)': 'onKeyUp($event)',
    '(window:blur)': 'before.set(false)',
  },
  template: `
    @if (photo(); as p) {
      <div class="flex h-9 shrink-0 items-center gap-3 border-b border-line bg-bg px-2 text-[12px]">
        <button class="icon-btn" title="Back to the grid · Esc" (click)="close.emit(p)">
          <y-icon name="grid" [size]="15" />
        </button>
        <span class="font-medium text-fg">{{ p.name }}</span>
        <span class="text-muted">{{ exif(p) }}</span>
        <span class="flex-1"></span>
        <y-marks-badges [photo]="p" />
        <span class="text-faint tabular-nums">{{ index() + 1 }} / {{ photos().length }}</span>
        <button
          class="btn h-7"
          [class.btn-primary]="ui.state().editPanel"
          [title]="'Edit panel · E'"
          (click)="toggleEdit()"
        >
          <y-icon name="smart" [size]="14" />Edit
        </button>
      </div>

      <div class="flex min-h-0 flex-1">
        <div
          #stage
          class="stage relative min-h-0 min-w-0 flex-1 overflow-hidden"
          [class.zoomed]="zoomed()"
          (mousedown)="onDown($event)"
          (click)="onStageClick($event)"
        >
          @if (!zoomed()) {
            <img class="fit" [src]="shown(p)" [alt]="p.name" draggable="false" />
            @if (before()) {
              <span class="pill pill-tonal absolute top-3 left-3">Original</span>
            }
          } @else {
            <div
              class="one"
              [style.width.px]="natural().w"
              [style.height.px]="natural().h"
              [style.transform]="pan()"
            >
              <img [src]="library.thumbUrl(p, 1600)" alt="" draggable="false" />
              <img [src]="library.fullUrl(p)" [alt]="p.name" draggable="false" />
            </div>
          }
        </div>
        @if (ui.state().editPanel) {
          <y-edit-panel />
        }
      </div>

      @if (ui.state().filmstrip) {
        <div
          #stripBox
          class="strip flex h-[76px] shrink-0 gap-1 overflow-x-auto border-t border-line bg-bg p-1"
        >
          @for (s of strip(); track s.photo.id) {
            <button
              class="frame"
              [class.current]="s.index === index()"
              [class.rejected]="s.photo.flag < 0"
              [attr.data-index]="s.index"
              [title]="s.photo.name"
              (click)="go(s.index)"
            >
              <img [src]="library.thumbUrl(s.photo, 480)" alt="" draggable="false" />
            </button>
          }
        </div>
      }
    }
  `,
  styles: `
    .stage {
      cursor: zoom-in;
    }
    .stage.zoomed {
      cursor: grab;
    }
    .fit {
      position: absolute;
      inset: 12px;
      width: calc(100% - 24px);
      height: calc(100% - 24px);
      object-fit: contain;
    }
    .one {
      position: absolute;
      left: 0;
      top: 0;
    }
    .one img {
      position: absolute;
      inset: 0;
      width: 100%;
      height: 100%;
    }
    .frame {
      flex: 0 0 auto;
      height: 100%;
      aspect-ratio: 1;
      display: flex;
      align-items: center;
      justify-content: center;
      border-radius: 3px;
      background: var(--canvas);
      padding: 3px;
    }
    .frame img {
      max-width: 100%;
      max-height: 100%;
      object-fit: contain;
    }
    .frame.current {
      box-shadow: inset 0 0 0 2px var(--accent);
    }
    .frame.rejected img {
      opacity: 0.3;
    }
  `,
})
export class PhotoView {
  protected readonly library = inject(Library)
  protected readonly ui = inject(UiState)
  private readonly host = inject<ElementRef<HTMLElement>>(ElementRef)
  private readonly stage = viewChild<ElementRef<HTMLElement>>('stage')
  private readonly stripEl = viewChild<ElementRef<HTMLElement>>('stripBox')

  readonly photos = input.required<Photo[]>()
  readonly startId = input.required<number>()
  readonly close = output<Photo>()

  readonly index = signal(0)
  readonly photo = computed(() => this.photos()[this.index()] ?? null)
  protected readonly develop = inject(Develop)
  /** B held: the original, as shot. */
  protected readonly before = signal(false)

  /**
   * What the stage shows: the original while B is held; the live render while editing (once it's for this
   * photo); otherwise the 1600 px thumbnail — which shows the saved edit.
   */
  protected shown(p: Photo): string {
    if (this.before()) return this.library.originalUrl(p)
    const preview = this.develop.preview()
    if (this.ui.state().editPanel && preview?.photoId === p.id) return preview.url
    return this.library.thumbUrl(p, 1600)
  }

  protected readonly zoomed = signal(false)
  /** Top-left of the 100 % image within the stage, in CSS px. */
  private readonly offset = signal({ x: 0, y: 0 })
  protected readonly pan = computed(() => `translate(${this.offset().x}px, ${this.offset().y}px)`)
  /** 100 % = one image pixel per screen pixel. */
  protected readonly natural = computed(() => {
    const p = this.photo()
    return { w: (p?.width ?? 1600) / devicePixelRatio, h: (p?.height ?? 1067) / devicePixelRatio }
  })

  protected readonly strip = computed(() => {
    const i = this.index()
    const photos = this.photos()
    const from = Math.max(0, i - STRIP)
    return photos.slice(from, i + STRIP + 1).map((photo, k) => ({ photo, index: from + k }))
  })

  private dragging: { x: number; y: number; ox: number; oy: number; moved: boolean } | null = null
  private currentId: number | null = null

  constructor() {
    effect(() => {
      const id = this.startId()
      untracked(() =>
        this.go(
          Math.max(
            0,
            this.photos().findIndex((p) => p.id === id),
          ),
        ),
      )
    })
    // The list changed (a mark hid the photo behind a filter): stay on the same photo if it's still there,
    // else on whichever took its place.
    effect(() => {
      const photos = this.photos()
      untracked(() => {
        const i = photos.findIndex((p) => p.id === this.currentId)
        if (i >= 0) this.index.set(i)
        else this.index.set(Math.min(this.index(), Math.max(0, photos.length - 1)))
        this.currentId = photos[this.index()]?.id ?? null
      })
    })
    effect(() => {
      this.index()
      queueMicrotask(() =>
        this.stripEl()
          ?.nativeElement.querySelector(`[data-index="${this.index()}"]`)
          ?.scrollIntoView({ inline: 'center', block: 'nearest' }),
      )
    })
    queueMicrotask(() => this.host.nativeElement.focus({ preventScroll: true }))

    // The Edit panel follows the photo in front; closing it (or the view) ends the editing session.
    effect(() => {
      const p = this.photo()
      const open = this.ui.state().editPanel
      untracked(() => (open && p ? this.develop.open(p.id) : this.develop.close()))
    })
    inject(DestroyRef).onDestroy(() => this.develop.close())

    // Previews are rendered at the size the stage shows them (device pixels), capped at the proxy's 2560.
    const observer = new ResizeObserver(([e]) =>
      this.develop.size.set(
        Math.min(2560, Math.max(e.contentRect.width, e.contentRect.height) * devicePixelRatio),
      ),
    )
    effect((cleanup) => {
      const el = this.stage()?.nativeElement
      if (!el) return
      observer.observe(el)
      cleanup(() => observer.unobserve(el))
    })
  }

  toggleEdit() {
    this.ui.update({ editPanel: !this.ui.state().editPanel })
  }

  protected onKeyUp(e: KeyboardEvent) {
    if (e.key.toLowerCase() === 'b') this.before.set(false)
  }

  go(index: number) {
    const photos = this.photos()
    if (!photos.length) return
    const i = Math.max(0, Math.min(photos.length - 1, index))
    this.index.set(i)
    this.currentId = photos[i].id
    this.zoomed.set(false)
    // Preload the neighbours' 1600 px versions.
    for (const d of [1, -1, 2]) {
      const n = photos[i + d]
      if (n) new Image().src = this.library.thumbUrl(n, 1600)
    }
  }

  /** Auto-advance after a mark. */
  advance() {
    this.go(this.index() + 1)
  }

  protected readonly exif = exifLine

  protected onKey(e: KeyboardEvent) {
    if (e.ctrlKey || e.altKey || e.metaKey) return
    // A focused slider or value box in the Edit panel keeps its own keys (arrows step the slider).
    if (e.target instanceof HTMLInputElement) return
    const keys: Record<string, () => void> = {
      ArrowRight: () => this.go(this.index() + 1),
      ArrowDown: () => this.go(this.index() + 1),
      ArrowLeft: () => this.go(this.index() - 1),
      ArrowUp: () => this.go(this.index() - 1),
      Home: () => this.go(0),
      End: () => this.go(this.photos().length - 1),
      ' ': () => this.toggleZoom(),
      b: () => this.before.set(true),
      B: () => this.before.set(true),
      Escape: () => (this.zoomed() ? this.zoomed.set(false) : this.close.emit(this.photo()!)),
    }
    const action = keys[e.key]
    if (!action) return
    e.preventDefault()
    e.stopPropagation()
    action()
  }

  /** 100 % around a point of the stage (its center from the keyboard). */
  private toggleZoom(at?: { x: number; y: number }) {
    if (this.zoomed()) {
      this.zoomed.set(false)
      return
    }
    const stage = this.stage()?.nativeElement
    const p = this.photo()
    if (!stage || !p) return
    const rect = stage.getBoundingClientRect()
    const point = at ?? { x: rect.width / 2, y: rect.height / 2 }
    // Where that point is on the fitted photo, as a fraction of the photo…
    const fitScale = Math.min((rect.width - 24) / (p.width ?? 1), (rect.height - 24) / (p.height ?? 1))
    const fitW = (p.width ?? 1) * fitScale
    const fitH = (p.height ?? 1) * fitScale
    const fx = Math.max(0, Math.min(1, (point.x - (rect.width - fitW) / 2) / fitW))
    const fy = Math.max(0, Math.min(1, (point.y - (rect.height - fitH) / 2) / fitH))
    // …stays under it at 100 %.
    const { w, h } = this.natural()
    this.offset.set(this.clamp(point.x - fx * w, point.y - fy * h))
    this.zoomed.set(true)
  }

  private clamp(x: number, y: number) {
    const stage = this.stage()?.nativeElement
    if (!stage) return { x, y }
    const { w, h } = this.natural()
    const sw = stage.clientWidth
    const sh = stage.clientHeight
    // Smaller than the stage: centered; bigger: no gap at the edges.
    return {
      x: w <= sw ? (sw - w) / 2 : Math.min(0, Math.max(sw - w, x)),
      y: h <= sh ? (sh - h) / 2 : Math.min(0, Math.max(sh - h, y)),
    }
  }

  protected onDown(e: MouseEvent) {
    if (e.button !== 0) return
    this.host.nativeElement.focus({ preventScroll: true })
    if (!this.zoomed()) return
    const o = this.offset()
    this.dragging = { x: e.clientX, y: e.clientY, ox: o.x, oy: o.y, moved: false }
    const move = (m: MouseEvent) => {
      const d = this.dragging
      if (!d) return
      if (Math.abs(m.clientX - d.x) + Math.abs(m.clientY - d.y) > 3) d.moved = true
      this.offset.set(this.clamp(d.ox + m.clientX - d.x, d.oy + m.clientY - d.y))
    }
    const up = () => {
      window.removeEventListener('mousemove', move)
      window.removeEventListener('mouseup', up)
      setTimeout(() => (this.dragging = null))
    }
    window.addEventListener('mousemove', move)
    window.addEventListener('mouseup', up)
  }

  protected onStageClick(e: MouseEvent) {
    // A click (not the end of a drag) toggles 100 % at that spot.
    if (this.dragging?.moved) return
    const rect = this.stage()!.nativeElement.getBoundingClientRect()
    this.toggleZoom({ x: e.clientX - rect.left, y: e.clientY - rect.top })
  }
}
