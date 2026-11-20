import {
  ChangeDetectionStrategy,
  Component,
  computed,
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
import { Icon } from '../ui/icon'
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
  imports: [Icon, MarksBadges],
  host: {
    class: 'absolute inset-0 z-10 flex flex-col bg-canvas focus-container',
    tabindex: '0',
    '(keydown)': 'onKey($event)',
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
      </div>

      <div
        #stage
        class="stage relative min-h-0 flex-1 overflow-hidden"
        [class.zoomed]="zoomed()"
        (mousedown)="onDown($event)"
        (click)="onStageClick($event)"
      >
        @if (!zoomed()) {
          <img class="fit" [src]="library.thumbUrl(p, 1600)" [alt]="p.name" draggable="false" />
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

  protected exif(p: Photo): string {
    return [
      p.takenAt?.replace('T', ' '),
      p.camera,
      p.lens,
      p.exposure && `${p.exposure} s`,
      p.aperture && `f/${p.aperture}`,
      p.iso && `ISO ${p.iso}`,
      p.focalLength && `${p.focalLength} mm`,
    ]
      .filter(Boolean)
      .join(' · ')
  }

  protected onKey(e: KeyboardEvent) {
    if (e.ctrlKey || e.altKey || e.metaKey) return
    const keys: Record<string, () => void> = {
      ArrowRight: () => this.go(this.index() + 1),
      ArrowDown: () => this.go(this.index() + 1),
      ArrowLeft: () => this.go(this.index() - 1),
      ArrowUp: () => this.go(this.index() - 1),
      Home: () => this.go(0),
      End: () => this.go(this.photos().length - 1),
      ' ': () => this.toggleZoom(),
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
