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
} from '@angular/core'
import { Library, Photo } from '../library/library'
import { exifLine } from '../library/photo-text'
import { Icon } from '../ui/icon'
import { MarksBadges } from './marks-badges'

/**
 * Several photos side by side, as large as they fit (docs/ui.md §2 "Survey"): a burst (Enter on a stack)
 * or the selection (N). ←/→ move between them, the culling keys mark the one in focus, Enter opens it in
 * the photo view, Esc goes back. Rejected ones dim but stay, so an undo doesn't reshuffle the tiles.
 */
@Component({
  selector: 'y-survey',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [Icon, MarksBadges],
  host: {
    class: 'absolute inset-0 z-10 flex flex-col bg-canvas focus-container',
    tabindex: '0',
    '(keydown)': 'onKey($event)',
  },
  template: `
    <div class="flex h-9 shrink-0 items-center gap-3 border-b border-line bg-bg px-2 text-[12px]">
      <button class="icon-btn" title="Back to the grid · Esc" (click)="close.emit(focused())">
        <y-icon name="grid" [size]="15" />
      </button>
      <span class="font-medium">{{ title() }}</span>
      @if (focused(); as p) {
        <span class="text-fg">{{ p.name }}</span>
        <span class="min-w-0 truncate text-muted">{{ exif(p) }}</span>
      }
      <span class="flex-1"></span>
      @if (focused(); as p) {
        <y-marks-badges [photo]="p" />
      }
      <span class="shrink-0 text-faint">←/→ · P X 0–5 · Enter · Esc</span>
    </div>
    <div
      class="tiles min-h-0 flex-1"
      [style.grid-template-columns]="'repeat(' + cols() + ', minmax(0, 1fr))'"
    >
      @for (p of photos(); track p.id; let i = $index) {
        <div
          class="tile"
          [class.focused]="i === index()"
          [class.rejected]="p.flag < 0"
          (mousedown)="index.set(i)"
          (dblclick)="open.emit(p)"
        >
          <img [src]="library.thumbUrl(p, 1600)" [alt]="p.name" draggable="false" />
          @if (p.burst?.best && p.burst!.size > 1) {
            <span class="badge pill pill-accent">suggested</span>
          }
        </div>
      }
    </div>
  `,
  styles: `
    .tiles {
      display: grid;
      gap: 6px;
      padding: 6px;
      grid-auto-rows: minmax(0, 1fr);
    }
    .tile {
      position: relative;
      display: flex;
      align-items: center;
      justify-content: center;
      min-height: 0;
      padding: 8px;
      border-radius: 4px;
      background: color-mix(in srgb, var(--canvas) 85%, black);
    }
    .tile.focused {
      box-shadow: inset 0 0 0 2px var(--accent);
    }
    .tile img {
      max-width: 100%;
      max-height: 100%;
      object-fit: contain;
    }
    .tile.rejected img {
      opacity: 0.3;
    }
    .badge {
      position: absolute;
      left: 12px;
      top: 12px;
    }
  `,
})
export class Survey {
  protected readonly library = inject(Library)
  private readonly host = inject<ElementRef<HTMLElement>>(ElementRef)

  readonly photos = input.required<Photo[]>()
  readonly startId = input<number | null>(null)
  readonly title = input('Survey')
  readonly close = output<Photo | null>()
  readonly open = output<Photo>()

  protected readonly exif = exifLine
  readonly index = signal(0)
  readonly focused = computed(() => this.photos()[this.index()] ?? null)
  /** Columns so the tiles come out roughly the shape of a 3:2 photo in this window. */
  protected readonly cols = computed(() => {
    const n = this.photos().length
    const aspect = window.innerWidth / Math.max(1, window.innerHeight - 80) / 1.5
    return Math.max(1, Math.min(n, Math.round(Math.sqrt(n * aspect))))
  })

  constructor() {
    effect(() => {
      const id = this.startId()
      untracked(() =>
        this.index.set(
          Math.max(
            0,
            this.photos().findIndex((p) => p.id === id),
          ),
        ),
      )
    })
    queueMicrotask(() => this.host.nativeElement.focus({ preventScroll: true }))
  }

  /** Auto-advance after a mark: the next tile (the last one stays). */
  advance() {
    this.index.update((i) => Math.min(this.photos().length - 1, i + 1))
  }

  protected onKey(e: KeyboardEvent) {
    if (e.ctrlKey || e.altKey || e.metaKey) return
    const n = this.photos().length
    const cols = this.cols()
    const moves: Record<string, number> = { ArrowRight: 1, ArrowLeft: -1, ArrowDown: cols, ArrowUp: -cols }
    if (e.key in moves) {
      e.preventDefault()
      e.stopPropagation()
      this.index.update((i) => Math.max(0, Math.min(n - 1, i + moves[e.key])))
    } else if (e.key === 'Enter' && this.focused()) {
      e.preventDefault()
      e.stopPropagation()
      this.open.emit(this.focused()!)
    } else if (e.key === 'Escape') {
      e.preventDefault()
      e.stopPropagation()
      this.close.emit(this.focused())
    }
  }
}
