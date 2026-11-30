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
import { HttpClient } from '@angular/common/http'
import { UiState } from '../core/ui-state'
import { Library, Photo } from '../library/library'
import { exifLine } from '../library/photo-text'
import { Icon } from '../ui/icon'
import { Develop } from '../develop/develop'
import { CropOverlay } from '../develop/crop-overlay'
import { MaskOverlay } from '../develop/mask-overlay'
import { HealOverlay } from '../develop/heal-overlay'
import { HealFrame, MAX_PATH, outputSize } from '../develop/develop'
import { EditPanel } from '../develop/edit-panel'
import { MarksBadges } from './marks-badges'

/** Frames either side of the current one kept in the filmstrip (and preloaded nearest first). */
const STRIP = 40

/** How far in Ctrl+scroll can go: 800 %. */
const MAX_ZOOM = 8

/**
 * One photo, as large as the window allows (docs/ui.md §2 "Photo view"). Fit by default; Ctrl+scroll (or a
 * trackpad pinch) zooms smoothly around the cursor, scroll and drag pan, a click or Space jumps between fit
 * and 100 % at that spot. ←/→ through the photos, Esc back. The 1600 px thumbnail (or the live render while
 * editing) shows at once; the full-resolution image loads only once the zoom goes past what that can show.
 * The next and previous photos are preloaded, so culling at the speed of your finger doesn't wait for the disk.
 */
@Component({
  selector: 'y-photo-view',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [Icon, MarksBadges, EditPanel, CropOverlay, MaskOverlay, HealOverlay],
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
        <button class="icon-btn" title="Full screen · F" (click)="toggleFullscreen()">
          <y-icon name="maximize" [size]="15" />
        </button>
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
          [class.picking]="develop.pickingFocus() || (develop.healMode() && develop.photoId() === p.id)"
          (mousedown)="onDown($event)"
          (mousemove)="onHover($event)"
          (mouseleave)="healCursor.set(null)"
          (click)="onStageClick($event)"
          (wheel)="onWheel($event)"
        >
          @if (develop.cropDraft() && develop.photoId() === p.id) {
            <y-crop-overlay [photo]="p" />
          }
          @let b = box();
          <div
            class="photo"
            [class.anim]="animate()"
            [style.left.px]="b.x"
            [style.top.px]="b.y"
            [style.width.px]="b.w"
            [style.height.px]="b.h"
          >
            <img [src]="shown(p)" [alt]="p.name" draggable="false" />
            @if (fullUrl(); as u) {
              <!-- Keyed by URL: a new edit drops the old full image at once instead of showing it stale. -->
              @for (x of [u]; track x) {
                <img [src]="x" alt="" draggable="false" />
              }
            }
            @if (develop.activeMask() && develop.photoId() === p.id && !before() && !develop.cropDraft()) {
              <y-mask-overlay [w]="b.w" [h]="b.h" />
            }
            @if (healShown() && develop.photoId() === p.id && !before() && !develop.cropDraft()) {
              <y-heal-overlay [w]="b.w" [h]="b.h" [draft]="healDraft()" [cursor]="healCursor()" />
            }
          </div>
          @if (before()) {
            <span class="pill pill-tonal absolute top-3 left-3">Original</span>
          }
          @if (zoomed()) {
            <button
              class="pill pill-tonal absolute bottom-3 left-3 tabular-nums"
              title="Back to fit · Ctrl+0 · Esc"
              (click)="$event.stopPropagation(); fit(true)"
            >
              {{ percent() }} %
            </button>
          }
        </div>
        @if (ui.state().editPanel) {
          <y-edit-panel />
        }
      </div>

      @if (fullscreen()) {
        <!-- Just the photo, edit included, as large as the screen: full resolution over the thumbnail. -->
        <div
          class="fs"
          [class.idle]="idle()"
          (mousemove)="wake()"
          (click)="toggleFullscreen()"
          (wheel)="$event.preventDefault()"
        >
          <img
            [src]="before() ? library.originalUrl(p) : library.thumbUrl(p, 1600)"
            alt=""
            draggable="false"
          />
          @if (!before()) {
            @for (u of [library.fullUrl(p)]; track u) {
              <img [src]="u" [alt]="p.name" draggable="false" />
            }
          }
          <div class="fs-caption">
            <span>{{ p.name }}</span>
            <span class="flex-1"></span>
            <y-marks-badges [photo]="p" />
            <span class="tabular-nums">{{ index() + 1 }} / {{ photos().length }}</span>
          </div>
        </div>
      }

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
    .stage.zoomed:active {
      cursor: grabbing;
    }
    .photo {
      position: absolute;
    }
    .stage.picking {
      cursor: crosshair;
    }
    /* Clicks, Space and the keys glide; the wheel and drags follow the hand directly. */
    .photo.anim {
      transition:
        left 180ms cubic-bezier(0.2, 0.7, 0.2, 1),
        top 180ms cubic-bezier(0.2, 0.7, 0.2, 1),
        width 180ms cubic-bezier(0.2, 0.7, 0.2, 1),
        height 180ms cubic-bezier(0.2, 0.7, 0.2, 1);
    }
    .photo img {
      position: absolute;
      inset: 0;
      width: 100%;
      height: 100%;
    }
    .fs {
      position: fixed;
      inset: 0;
      z-index: 100;
      background: #121212;
      cursor: zoom-out;
    }
    .fs.idle {
      cursor: none;
    }
    .fs img {
      position: absolute;
      inset: 0;
      width: 100%;
      height: 100%;
      object-fit: contain;
    }
    /* Name, marks and position: there while the mouse moves, gone when it rests. */
    .fs-caption {
      position: absolute;
      left: 0;
      right: 0;
      bottom: 0;
      display: flex;
      align-items: center;
      gap: 12px;
      padding: 10px 16px;
      background: linear-gradient(transparent, rgb(0 0 0 / 0.55));
      color: #ddd;
      font-size: 12px;
      transition: opacity 250ms;
    }
    .fs.idle .fs-caption {
      opacity: 0;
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
  private readonly http = inject(HttpClient)
  /** B held: the original, as shot. */
  protected readonly before = signal(false)
  /** Full screen: just the photo (F). */
  readonly fullscreen = signal(false)
  /** Full screen and the mouse resting: cursor and caption hidden. */
  protected readonly idle = signal(false)
  private idleTimer = 0
  /** Headless (a browser tab, no desktop window): the browser's own full screen is used instead. */
  private browserFullscreen = false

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

  /** The heal tool's stroke being painted (box px), and where the pointer is over the photo while healing. */
  protected readonly healDraft = signal<{ x: number; y: number }[] | null>(null)
  protected readonly healCursor = signal<{ x: number; y: number } | null>(null)

  /** Heal spots drawn over the photo: while healing or deciding on found specks, unless hidden. */
  protected readonly healShown = computed(
    () =>
      this.develop.spotsShown() &&
      (this.develop.healMode() || this.develop.proposals() !== null || this.develop.selectedSpot() !== null),
  )

  /** Zoom as a factor of 100 % (1 = one image pixel per screen pixel); null = fit. */
  private readonly zoom = signal<number | null>(null)
  /** Top-left of the photo in the stage while zoomed, in CSS px. */
  private readonly offset = signal({ x: 0, y: 0 })
  protected readonly animate = signal(false)
  private readonly stageSize = signal({ w: 0, h: 0 })

  /**
   * 100 %, in CSS px: one image pixel per device pixel — of the photo as edited (cropped, turned). While
   * editing, from the recipe being made, so a new crop has the right shape before it's even saved.
   */
  protected readonly natural = computed(() => {
    const p = this.photo()
    if (!p) return { w: 1600 / devicePixelRatio, h: 1067 / devicePixelRatio }
    const editing = this.ui.state().editPanel && this.develop.photoId() === p.id && !this.before()
    const { w, h } = editing
      ? outputSize(p.width ?? 1600, p.height ?? 1067, this.develop.recipe())
      : this.before()
        ? { w: p.width ?? 1600, h: p.height ?? 1067 }
        : { w: p.outWidth ?? p.width ?? 1600, h: p.outHeight ?? p.height ?? 1067 }
    return { w: w / devicePixelRatio, h: h / devicePixelRatio }
  })
  private readonly cropOverlay = viewChild(CropOverlay)
  /** The zoom at which the photo fits the stage (with a margin); never above 100 %. */
  private readonly fitZoom = computed(() => {
    const { w, h } = this.stageSize()
    const n = this.natural()
    if (!w || !h) return 1
    return Math.min(1, (w - 24) / n.w, (h - 24) / n.h)
  })
  private readonly current = computed(() => this.zoom() ?? this.fitZoom())
  readonly zoomed = computed(() => this.zoom() !== null)
  protected readonly percent = computed(() => Math.round(this.current() * 100))

  /** Where the photo is drawn in the stage: centered when it fits, else where panning left it. */
  protected readonly box = computed(() => {
    const z = this.current()
    const n = this.natural()
    const w = n.w * z
    const h = n.h * z
    const { w: sw, h: sh } = this.stageSize()
    const o = this.zoom() === null ? { x: (sw - w) / 2, y: (sh - h) / 2 } : this.offset()
    return { x: o.x, y: o.y, w, h }
  })

  /**
   * The full-resolution image, once the zoom shows more pixels than the base image has (the 1600 px
   * thumbnail, or the live render at the stage's size while editing). With an edit, it's the export-quality
   * render of the saved recipe.
   */
  protected readonly fullUrl = computed(() => {
    const p = this.photo()
    if (!p || this.before() || this.zoom() === null) return null
    const editing = this.ui.state().editPanel && this.develop.preview()?.photoId === p.id
    const base = editing ? this.develop.size() : 1600
    const shownEdge = Math.max(p.width ?? 0, p.height ?? 0) * this.current()
    return shownEdge > base * 1.1 ? this.library.fullUrl(p) : null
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
    inject(DestroyRef).onDestroy(() => {
      this.develop.close()
      clearTimeout(this.idleTimer)
      if (this.fullscreen()) this.toggleFullscreen()
    })
    // The browser's own Esc (headless full screen) ends ours too.
    const onFsChange = () => {
      if (this.browserFullscreen && !document.fullscreenElement && this.fullscreen()) {
        this.browserFullscreen = false
        this.fullscreen.set(false)
      }
    }
    document.addEventListener('fullscreenchange', onFsChange)
    inject(DestroyRef).onDestroy(() => document.removeEventListener('fullscreenchange', onFsChange))

    // Previews are rendered at the size the stage shows them (device pixels), capped at the proxy's 2560.
    const observer = new ResizeObserver(([e]) => {
      this.stageSize.set({ w: e.contentRect.width, h: e.contentRect.height })
      this.develop.size.set(
        Math.min(2560, Math.max(e.contentRect.width, e.contentRect.height) * devicePixelRatio),
      )
      // A resized window keeps a zoomed photo inside the stage.
      const z = untracked(this.zoom)
      if (z !== null) this.offset.update((o) => this.clamp(o.x, o.y, z))
    })
    effect((cleanup) => {
      const el = this.stage()?.nativeElement
      if (!el) return
      // Measured right away too: the observer's first report waits for a frame (and a hidden window draws none).
      untracked(() => this.stageSize.set({ w: el.clientWidth, h: el.clientHeight }))
      observer.observe(el)
      cleanup(() => observer.unobserve(el))
    })
  }

  /**
   * Full screen: the desktop window goes full screen (no title bar, no taskbar) and only the photo shows,
   * at full resolution with its edit. ←/→ and the marks keep working; Esc, F or a click leave.
   */
  toggleFullscreen() {
    const on = !this.fullscreen()
    this.fullscreen.set(on)
    this.wake()
    this.http.post('/api/window/fullscreen', { on }).subscribe({
      error: () => {
        // No desktop window: the browser's full screen.
        this.browserFullscreen = on
        if (on) document.documentElement.requestFullscreen?.().catch(() => undefined)
        else if (document.fullscreenElement) document.exitFullscreen().catch(() => undefined)
      },
    })
  }

  protected wake() {
    this.idle.set(false)
    clearTimeout(this.idleTimer)
    this.idleTimer = window.setTimeout(() => this.idle.set(true), 1500)
  }

  /** Crop mode (R): opens the Edit panel if it's closed (cropping is part of the edit). */
  crop() {
    if (!this.ui.state().editPanel) this.ui.update({ editPanel: true })
    this.fit()
    this.develop.startCrop()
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
    this.animate.set(false)
    this.zoom.set(null)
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
    // Crop mode takes the keyboard: Enter / Esc / X there, nothing else (no marks, no browsing) meanwhile.
    if (this.develop.cropDraft()) {
      if (e.target instanceof HTMLInputElement && e.key !== 'Enter' && e.key !== 'Escape') return
      this.cropOverlay()?.onKey(e)
      e.preventDefault()
      e.stopPropagation()
      return
    }
    if (this.healKeys(e)) {
      e.preventDefault()
      e.stopPropagation()
      return
    }
    // Esc puts a selected mask down first (its handles go away), before it would close anything.
    if (e.key === 'Escape' && this.develop.pickingFocus()) {
      e.preventDefault()
      e.stopPropagation()
      this.develop.pickingFocus.set(false)
      return
    }
    if (e.key === 'Escape' && this.develop.selectedMask() !== null) {
      e.preventDefault()
      e.stopPropagation()
      this.develop.selectedMask.set(null)
      return
    }
    // Ctrl+0 fit, Ctrl+1 100 %, Ctrl+= / Ctrl+- step (by physical key, like the digits elsewhere).
    if ((e.ctrlKey || e.metaKey) && !e.altKey && !e.shiftKey) {
      const center = this.center()
      const zoomKeys: Record<string, () => void> = {
        Digit0: () => this.fit(true),
        Numpad0: () => this.fit(true),
        Digit1: () => this.zoomTo(1, center, true),
        Numpad1: () => this.zoomTo(1, center, true),
        Equal: () => this.zoomTo(this.current() * 1.25, center, true),
        NumpadAdd: () => this.zoomTo(this.current() * 1.25, center, true),
        Minus: () => this.zoomTo(this.current() / 1.25, center, true),
        NumpadSubtract: () => this.zoomTo(this.current() / 1.25, center, true),
      }
      const zoomAction = zoomKeys[e.code]
      if (zoomAction) {
        e.preventDefault()
        e.stopPropagation()
        zoomAction()
      }
      return
    }
    if (e.altKey) return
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
      Escape: () =>
        this.fullscreen()
          ? this.toggleFullscreen()
          : this.zoomed()
            ? this.fit(true)
            : this.close.emit(this.photo()!),
    }
    const action = keys[e.key]
    if (!action) return
    e.preventDefault()
    e.stopPropagation()
    action()
  }

  /**
   * The heal tool's keys: Delete removes the picked spot, [ and ] size it (or the next one), Esc puts the spot down,
   * then drops found specks, then leaves the tool. True when the key was the tool's.
   */
  private healKeys(e: KeyboardEvent): boolean {
    const d = this.develop
    if (e.target instanceof HTMLInputElement || e.ctrlKey || e.metaKey || e.altKey) return false
    const i = d.selectedSpot()
    if ((e.key === 'Delete' || e.key === 'Backspace') && i !== null) {
      d.removeSpot(i)
      return true
    }
    if ((e.key === '[' || e.key === ']') && (d.healMode() || i !== null)) {
      const k = e.key === ']' ? 1.2 : 1 / 1.2
      const spot = i !== null ? d.spots()[i] : null
      if (spot) d.updateSpot(i!, { r: Math.min(0.1, Math.max(0.0005, spot.r * k)) }, 'set', 'Resize spot')
      else d.spotSize.set(Math.min(0.1, Math.max(0.0005, d.spotSize() * k)))
      return true
    }
    if (e.key !== 'Escape') return false
    if (i !== null) d.selectedSpot.set(null)
    else if (d.proposals() !== null) d.discardProposals()
    else if (d.healMode()) d.toggleHeal(false)
    else return false
    return true
  }

  private center() {
    const { w, h } = this.stageSize()
    return { x: w / 2, y: h / 2 }
  }

  fit(animate = false) {
    this.animate.set(animate)
    this.zoom.set(null)
  }

  /**
   * Zooms to `z` (clamped between fit and 800 %) keeping the image point under `at` (stage px) where it is.
   * Reaching fit or below snaps back to fit.
   */
  private zoomTo(z: number, at: { x: number; y: number }, animate = false) {
    const fit = this.fitZoom()
    this.animate.set(animate)
    if (z <= fit * 1.0001) {
      this.zoom.set(null)
      return
    }
    const next = Math.min(MAX_ZOOM, z)
    const b = this.box()
    const z0 = this.current()
    // The image point under the cursor, in 100 % pixels…
    const ix = (at.x - b.x) / z0
    const iy = (at.y - b.y) / z0
    // …stays under it.
    this.offset.set(this.clamp(at.x - ix * next, at.y - iy * next, next))
    this.zoom.set(next)
  }

  /** Space / a click: 100 % at that spot (twice that for a photo smaller than the stage), or back to fit. */
  private toggleZoom(at?: { x: number; y: number }) {
    if (this.zoomed()) this.fit(true)
    else this.zoomTo(Math.max(1, this.fitZoom() * 2), at ?? this.center(), true)
  }

  /** Smaller than the stage: centered; bigger: no gap at the edges. */
  private clamp(x: number, y: number, z: number) {
    const { w: sw, h: sh } = this.stageSize()
    const n = this.natural()
    const w = n.w * z
    const h = n.h * z
    return {
      x: w <= sw ? (sw - w) / 2 : Math.min(0, Math.max(sw - w, x)),
      y: h <= sh ? (sh - h) / 2 : Math.min(0, Math.max(sh - h, y)),
    }
  }

  /**
   * Ctrl+wheel (a trackpad pinch arrives as one too) zooms around the cursor: about 16 % per mouse-wheel
   * notch, continuously for a pinch. Without Ctrl, a zoomed photo pans (Shift turns the wheel sideways).
   */
  protected onWheel(e: WheelEvent) {
    if (this.develop.cropDraft()) return
    const lines = e.deltaMode === 1 ? 16 : e.deltaMode === 2 ? 400 : 1
    const dx = e.deltaX * lines
    const dy = e.deltaY * lines
    const rect = this.stage()!.nativeElement.getBoundingClientRect()
    if (e.ctrlKey || e.metaKey) {
      e.preventDefault()
      this.zoomTo(this.current() * Math.exp(-dy * 0.0015), {
        x: e.clientX - rect.left,
        y: e.clientY - rect.top,
      })
      return
    }
    const z = this.zoom()
    if (z === null) return
    e.preventDefault()
    this.animate.set(false)
    const [px, py] = e.shiftKey ? [dy, dx] : [dx, dy]
    this.offset.update((o) => this.clamp(o.x - px, o.y - py, z))
  }

  /** The pointer over the photo box (box px), or null outside it. */
  private boxPoint(e: MouseEvent, inside = true) {
    const rect = this.stage()!.nativeElement.getBoundingClientRect()
    const b = this.box()
    const x = e.clientX - rect.left - b.x
    const y = e.clientY - rect.top - b.y
    if (inside && (x < 0 || y < 0 || x > b.w || y > b.h)) return null
    return { x, y }
  }

  private healing() {
    return this.develop.healMode() && this.develop.photoId() === this.photo()?.id && !this.develop.cropDraft()
  }

  protected onHover(e: MouseEvent) {
    if (this.healing()) this.healCursor.set(this.boxPoint(e))
    else if (this.healCursor()) this.healCursor.set(null)
  }

  /**
   * The heal tool: a click heals (or clones) a spot there, a drag paints a stroke — points kept about half a brush
   * radius apart, in the photo as shot whatever the turns and crop. (Panning while healing: the wheel.)
   */
  private paint(e: MouseEvent) {
    const start = this.boxPoint(e)
    if (!start) return
    e.preventDefault()
    const b = this.box()
    const frame = new HealFrame(this.develop.recipe(), b.w, b.h)
    const step = Math.max(2, this.develop.spotSize() * frame.scale * 0.4)
    const pts = [start]
    const move = (m: MouseEvent) => {
      const q = this.boxPoint(m, false)!
      this.healCursor.set(q)
      const last = pts[pts.length - 1]
      if (Math.hypot(q.x - last.x, q.y - last.y) < step || pts.length > MAX_PATH) return
      pts.push(q)
      this.healDraft.set([...pts])
    }
    const up = () => {
      window.removeEventListener('mousemove', move)
      window.removeEventListener('mouseup', up)
      this.healDraft.set(null)
      // The click that follows this mouseup is ours, not a zoom.
      this.paintedAt = Date.now()
      const uv = pts.map((p) => frame.fromBox(p.x, p.y))
      const [first, ...rest] = uv
      if (first.u < 0 || first.v < 0 || first.u > 1 || first.v > 1) return
      const clamp = (v: number) => Math.min(1, Math.max(0, v))
      this.develop.addSpot(
        first.u,
        first.v,
        rest.length ? rest.flatMap((p) => [clamp(p.u), clamp(p.v)]) : undefined,
      )
    }
    window.addEventListener('mousemove', move)
    window.addEventListener('mouseup', up)
  }

  private paintedAt = 0

  protected onDown(e: MouseEvent) {
    if (e.button !== 0 || this.develop.cropDraft()) return
    this.host.nativeElement.focus({ preventScroll: true })
    if (this.healing()) {
      this.paint(e)
      return
    }
    const z = this.zoom()
    if (z === null) return
    this.animate.set(false)
    const o = this.offset()
    this.dragging = { x: e.clientX, y: e.clientY, ox: o.x, oy: o.y, moved: false }
    const move = (m: MouseEvent) => {
      const d = this.dragging
      if (!d) return
      if (Math.abs(m.clientX - d.x) + Math.abs(m.clientY - d.y) > 3) d.moved = true
      this.offset.set(this.clamp(d.ox + m.clientX - d.x, d.oy + m.clientY - d.y, this.zoom() ?? z))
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
    if (this.dragging?.moved || this.develop.cropDraft()) return
    const rect = this.stage()!.nativeElement.getBoundingClientRect()
    // Picking the focus for background blur: the click is the point, in the frame before the crop.
    if (this.develop.pickingFocus()) {
      const b = this.box()
      const fx = (e.clientX - rect.left - b.x) / b.w
      const fy = (e.clientY - rect.top - b.y) / b.h
      if (fx < 0 || fy < 0 || fx > 1 || fy > 1) return
      const c = this.develop.recipe().crop ?? { x: 0, y: 0, w: 1, h: 1 }
      this.develop.setFocus({ x: c.x + fx * c.w, y: c.y + fy * c.h })
      return
    }
    // The heal tool painted on mousedown / mouseup (onDown); its click isn't a zoom.
    if (this.develop.healMode() || Date.now() - this.paintedAt < 400) return
    this.toggleZoom({ x: e.clientX - rect.left, y: e.clientY - rect.top })
  }
}
