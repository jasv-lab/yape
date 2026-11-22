import { HttpClient } from '@angular/common/http'
import {
  ChangeDetectionStrategy,
  Component,
  computed,
  effect,
  inject,
  signal,
  untracked,
  viewChild,
} from '@angular/core'
import { filter, map, of, switchMap } from 'rxjs'
import { Dialog } from '@angular/cdk/dialog'
import { takeUntilDestroyed } from '@angular/core/rxjs-interop'
import { AiModels } from './core/ai-models'
import { Claude } from './core/claude'
import { Events } from './core/events'
import { Undo } from './core/undo'
import { Develop } from './develop/develop'
import { ExportDialog } from './develop/export-dialog'
import { FilterBar } from './culling/filter-bar'
import { Marks } from './culling/marks'
import { PhotoView } from './culling/photo-view'
import { Survey } from './culling/survey'
import { Commands } from './core/commands'
import { NO_FILTERS, UiState } from './core/ui-state'
import { Updates } from './core/updates'
import { errorText, Library, Photo } from './library/library'
import { LibraryActions, THUMB_SIZES } from './library/library-actions'
import { PhotoGrid } from './library/photo-grid'
import { Palette } from './palette/palette'
import { ClaudePill } from './shell/claude-pill'
import { McpDialog } from './shell/mcp-dialog'
import { Sidebar } from './shell/sidebar'
import { StatusBar } from './shell/status-bar'
import { Icon } from './ui/icon'
import { Confirm } from './ui/confirm-dialog'
import { Notices, NoticesHost } from './ui/notices'

/**
 * The window: top bar, sidebar, the main area (Grid now; Photo view and the Edit panel with the Library
 * and Develop modules) and the status bar. Layout per docs/ui.md §2.
 */
/** What a history entry reopens: a photo, or a survey of these photos. */
type Overlay =
  { mode: 'photo'; startId: number } | { mode: 'survey'; ids: number[]; start: number | null; title: string }

/** How a running / finished merge is named (stitches are the default). */
const MERGES: Record<string, { running: string; done: string }> = {
  hdr: { running: 'Merging to HDR', done: 'The HDR photo' },
  average: { running: 'Averaging', done: 'The long exposure' },
  median: { running: 'Cleaning up', done: 'The cleaned-up photo' },
  superres: { running: 'Upscaling from', done: 'The 2× photo' },
  astro: { running: 'Stacking', done: 'The stacked night sky' },
  'astro-ground': { running: 'Stacking', done: 'The stacked night sky' },
}

const STATE_KEY = 'yape'

@Component({
  selector: 'app-root',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [Icon, ClaudePill, Sidebar, StatusBar, PhotoGrid, NoticesHost, FilterBar, PhotoView, Survey],
  host: {
    class: 'flex h-full flex-col',
    '(window:keydown)': 'commands.handleKey($event)',
    '(window:popstate)': 'onPopState($event)',
    '(window:mouseup)': 'onMouseUp($event)',
  },
  template: `
    <header class="flex h-10 shrink-0 items-center gap-2 border-b border-line bg-bg px-2">
      <button
        class="icon-btn"
        [title]="commands.tooltip('view.sidebar')"
        (click)="commands.execute('view.sidebar')"
      >
        <y-icon name="sidebar" />
      </button>
      <span class="min-w-0 truncate px-1 font-medium">{{ title() }}</span>

      <button
        class="mx-auto flex h-7 w-[min(420px,40vw)] items-center gap-2 rounded-md border border-line bg-sunken px-2.5 text-faint hover:border-line-strong hover:text-muted"
        (click)="commands.execute('app.palette')"
      >
        <y-icon name="search" [size]="14" />
        <span class="truncate">Search or run a command</span>
        <kbd class="ml-auto font-sans text-[11px]">Ctrl+K</kbd>
      </button>

      <!-- Right side: the Claude pill (docs/ui.md §7), only while Claude is using yape. -->
      <div class="flex min-w-[60px] justify-end"><y-claude-pill /></div>
    </header>

    <div class="flex min-h-0 flex-1">
      @if (sidebar()) {
        <y-sidebar />
      }
      <main class="relative flex min-w-0 flex-1 flex-col bg-canvas">
        @if (library.folders().length === 0 && !library.loading()) {
          <div class="m-auto flex max-w-sm flex-col items-center gap-3 text-center">
            <y-icon name="photos" [size]="40" class="text-faint" />
            <h1 class="text-[15px] font-medium">No folders yet</h1>
            <p class="text-[12.5px] leading-relaxed text-muted">
              Add a folder of JPEGs or TIFFs. yape reads it where it is — nothing is imported or copied, and
              the originals are never written.
            </p>
            <button
              class="btn btn-primary mt-1"
              [title]="commands.tooltip('library.addFolder')"
              (click)="actions.addFolder()"
            >
              <y-icon name="folder-plus" [size]="14" />
              Add folder…
            </button>
          </div>
        } @else {
          <div
            class="flex h-9 shrink-0 items-center gap-3 border-b border-line bg-bg px-3 text-[12px] text-muted"
          >
            <y-filter-bar />
            <span class="flex-1"></span>
            <y-icon name="minus" [size]="12" class="text-faint" />
            <input
              type="range"
              class="w-28 accent-[var(--accent)]"
              min="0"
              [max]="sizes.length - 1"
              step="1"
              [value]="sizeIndex()"
              (input)="setSize($any($event.target).valueAsNumber)"
              title="Thumbnail size · Ctrl+scroll over the photos, or - and ="
              aria-label="Thumbnail size"
            />
            <y-icon name="plus" [size]="12" class="text-faint" />
          </div>
          @if (library.shown().length) {
            <y-photo-grid
              [photos]="library.shown()"
              [viewKey]="viewKey()"
              [size]="thumbSize()"
              (zoom)="actions.resize($event)"
              (open)="openPhoto($event)"
            />
          } @else if (library.visible().length) {
            <p class="m-auto text-[12.5px] text-muted">
              No photos match the filters.
              <button class="text-accent hover:underline" (click)="library.setFilters(noFilters)">
                Clear them
              </button>
            </p>
          } @else {
            <p class="m-auto text-[12.5px] text-muted">{{ emptyText() }}</p>
          }
          @if (mode() === 'photo' && photoStart() !== null) {
            <y-photo-view [photos]="photoList()" [startId]="photoStart()!" (close)="backToGrid($event.id)" />
          } @else if (mode() === 'survey') {
            <y-survey
              [photos]="surveyPhotos()"
              [startId]="surveyStart()"
              [title]="surveyTitle()"
              (close)="backToGrid($event?.id ?? null)"
              (open)="openSingle($event)"
            />
          }
        }
      </main>
    </div>

    <y-status-bar [selected]="selectedCount()" [exporting]="exporting()" [stitching]="stitching()" />
    <y-notices />
  `,
})
export class App {
  protected readonly commands = inject(Commands)
  protected readonly library = inject(Library)
  protected readonly actions = inject(LibraryActions)
  private readonly palette = inject(Palette)
  private readonly ui = inject(UiState)
  private readonly updates = inject(Updates)
  private readonly grid = viewChild(PhotoGrid)
  private readonly photoView = viewChild(PhotoView)
  private readonly survey = viewChild(Survey)
  private readonly marks = inject(Marks)
  private readonly confirm = inject(Confirm)
  private readonly aiModels = inject(AiModels)
  private readonly notices = inject(Notices)
  private readonly http = inject(HttpClient)
  private readonly undo = inject(Undo)
  private readonly develop = inject(Develop)
  private readonly events = inject(Events)
  private readonly dialog = inject(Dialog)
  private readonly claude = inject(Claude)
  /** An export in progress, for the status bar. */
  protected readonly exporting = signal<{ done: number; total: number } | null>(null)
  /** The stitch or merge running now, for the status bar. */
  protected readonly stitching = signal<{ label: string; count: number } | null>(null)

  protected readonly noFilters = NO_FILTERS
  /** What's in front: the grid, one photo, or several side by side (docs/ui.md §2). */
  protected readonly mode = signal<'grid' | 'photo' | 'survey'>('grid')
  /** The photo to focus in the grid when an overlay closes (the one you were looking at). */
  private lastSeen: number | null = null
  protected readonly photoStart = signal<number | null>(null)
  private readonly surveyIds = signal<number[]>([])
  protected readonly surveyStart = signal<number | null>(null)
  protected readonly surveyTitle = signal('Survey')
  protected readonly viewKey = computed(() => `${this.library.view().folderId}:${this.library.view().dir}`)

  /** The photo view goes through what the grid shows; a burst frame opened from a survey, through all of them. */
  protected readonly photoList = computed(() => {
    const shown = this.library.shown()
    const start = this.photoStart()
    return shown.some((p) => p.id === start) ? shown : this.library.filtered()
  })
  /** The survey's photos, live (their marks change while you look at them). */
  protected readonly surveyPhotos = computed(() => {
    const byId = new Map(this.library.photos().map((p) => [p.id, p]))
    return this.surveyIds()
      .map((id) => byId.get(id))
      .filter((p): p is Photo => !!p)
  })

  protected readonly sizes = THUMB_SIZES
  protected readonly sidebar = computed(() => this.ui.state().sidebar)
  protected readonly thumbSize = computed(() => this.ui.state().thumbSize)
  protected readonly sizeIndex = computed(() => {
    const i = THUMB_SIZES.findIndex((s) => s >= this.thumbSize())
    return i < 0 ? THUMB_SIZES.length - 1 : i
  })
  protected readonly selectedCount = computed(() => this.grid()?.selected().size ?? 0)

  protected readonly title = computed(() => {
    const folder = this.library.viewFolder()
    if (!folder) return 'All photos'
    const dir = this.library.view().dir
    return dir ? `${folder.name} / ${dir.split('/').join(' / ')}` : folder.name
  })

  protected readonly emptyText = computed(() => {
    if (this.library.loading()) return 'Loading…'
    const folder = this.library.viewFolder()
    if (folder?.scan || (!folder && this.library.scanning().length)) return 'Scanning…'
    return folder ? 'No JPEGs or TIFFs in this folder.' : 'No photos yet.'
  })

  protected setSize(index: number) {
    this.ui.update({ thumbSize: THUMB_SIZES[index] })
  }

  /** Enter / double-click in the grid: a collapsed burst opens side by side, anything else on its own. */
  protected openPhoto(p: Photo) {
    if (p.burst && !this.library.expandedBursts().has(p.burst.id)) {
      const frames = this.library.burstOf(p.burst.id)
      this.openSurvey(
        frames.map((f) => f.id),
        frames.find((f) => f.burst?.best)?.id ?? p.id,
        `Burst of ${frames.length}`,
      )
    } else this.openSingle(p)
  }

  protected openSingle(p: Photo) {
    this.open({ mode: 'photo', startId: p.id })
  }

  private openSurvey(ids: number[], start: number | null, title: string) {
    this.open({ mode: 'survey', ids, start, title })
  }

  /**
   * Opening a photo or a survey is a history entry, so browser back / forward (Alt+←/→, the mouse's back
   * and forward buttons) move between them and the grid, like pages. A survey's entry is updated with the
   * tile in focus before a photo opens from it, so coming back lands on that tile.
   */
  private open(overlay: Overlay) {
    const current = history.state?.[STATE_KEY] as Overlay | undefined
    const tile = this.survey()?.focused()?.id
    if (current?.mode === 'survey' && tile !== undefined)
      history.replaceState({ [STATE_KEY]: { ...current, start: tile } }, '')
    history.pushState({ [STATE_KEY]: overlay }, '')
    this.show(overlay)
  }

  /** Esc / the grid button in a photo view or survey: one step back, as the browser's back would. */
  protected backToGrid(id: number | null) {
    this.lastSeen = id
    if (history.state?.[STATE_KEY]) history.back()
    else this.show(null)
  }

  /** Shows an overlay (or the grid) without touching history: from open(), and from back / forward. */
  private show(overlay: Overlay | null) {
    if (!overlay) {
      const id = this.lastSeen ?? this.photoView()?.photo()?.id ?? this.survey()?.focused()?.id ?? null
      this.lastSeen = null
      this.mode.set('grid')
      queueMicrotask(() => {
        const grid = this.grid()
        if (!grid) return
        if (id !== null) grid.focusPhoto(id)
        grid.focusGrid()
      })
    } else if (overlay.mode === 'photo') {
      this.photoStart.set(overlay.startId)
      this.mode.set('photo')
    } else {
      this.surveyIds.set(overlay.ids)
      this.surveyStart.set(overlay.start)
      this.surveyTitle.set(overlay.title)
      this.mode.set('survey')
    }
  }

  protected onPopState(e: PopStateEvent) {
    this.show((e.state?.[STATE_KEY] as Overlay | undefined) ?? null)
  }

  /**
   * The mouse's back / forward buttons, handled here rather than left to the web view: the same in a
   * browser tab (headless dev) and in WebView2, and never leaving the app.
   */
  protected onMouseUp(e: MouseEvent) {
    if (e.button !== 3 && e.button !== 4) return
    e.preventDefault()
    if (e.button === 3) history.back()
    else history.forward()
  }

  private exportDialog(ids: number[]) {
    this.dialog.open(ExportDialog, { data: { ids }, autoFocus: 'first-tabbable', restoreFocus: true })
  }

  /** Frames of one scene, merged into a new photo (Develop/Stacking.cs): which merge is the question. */
  private merge(ids: number[]) {
    this.confirm
      .ask({
        title: `Merge ${ids.length} photos?`,
        message:
          "Frames of one scene, handheld is fine: they're lined up first. HDR: bracketed exposures into one with " +
          'detail in the highlights and shadows. Long exposure: the average of a burst, silky water and less noise ' +
          '(10+ frames). Remove moving things: whatever passed through a still scene goes (3+ frames). The result is ' +
          'a new photo in yape-derived; the photos themselves are left alone. Upscale 2×: a handheld burst (4+ ' +
          'frames, 8+ better) gives a photo twice as big with real detail from all of them.',
        actions: [
          { id: 'hdr', label: 'HDR' },
          { id: 'average', label: 'Long exposure' },
          { id: 'median', label: 'Remove moving things' },
          { id: 'superres', label: 'Upscale 2×' },
          { id: 'astro', label: 'Night sky…' },
          { id: 'cancel', label: 'Cancel' },
        ],
      })
      .pipe(
        filter(
          (a): a is 'hdr' | 'average' | 'median' | 'superres' | 'astro' =>
            a === 'hdr' || a === 'average' || a === 'median' || a === 'superres' || a === 'astro',
        ),
        switchMap((mode) => (mode === 'astro' ? this.nightSkyMode(ids) : of(mode))),
        filter((mode): mode is string => !!mode),
        switchMap((mode) => this.http.post('/api/stitch', { ids, mode })),
      )
      .subscribe({ error: (e) => this.notices.show(errorText(e), 'error') })
  }

  /**
   * Night sky: the stars turn between frames, a tripod's ground doesn't — so is there ground? With ground, the sky
   * mask (AI, made for the middle frame; the model is asked for once) tells them apart. Emits the mode, or null.
   */
  private nightSkyMode(ids: number[]) {
    return this.confirm
      .ask({
        title: 'Is there ground in the frames?',
        message:
          'Tripod frames of the night sky are stacked on their stars (they turn a little between frames) and the ' +
          'noise drops with every frame; satellites and planes in single frames go. Ground (hills, trees, a ' +
          'building) stays still on a tripod, so it is stacked as it is — the sky mask tells the two apart.',
        actions: [
          { id: 'astro-ground', label: 'Yes, sky and ground' },
          { id: 'astro', label: 'No, only sky' },
          { id: 'cancel', label: 'Cancel' },
        ],
      })
      .pipe(
        switchMap((a) => {
          if (a === 'astro') return of('astro')
          if (a !== 'astro-ground') return of(null)
          const middle = ids[Math.floor(ids.length / 2)]
          return this.aiModels.prepare(middle, 'sky').pipe(map((ok) => (ok ? 'astro-ground' : null)))
        }),
      )
  }

  /** Asks how the photos were taken (that picks the stitcher's model), then queues the stitch. */
  private stitch(ids: number[]) {
    this.confirm
      .ask({
        title: `Stitch ${ids.length} photos?`,
        message:
          'They should overlap by about a third, neighbour to neighbour. The panorama becomes a new photo in ' +
          'yape-derived next to them, cropped to its straight edges (the crop is an edit, so it can be undone); ' +
          'the photos themselves are left alone. Taking a while for big ones is normal.',
        actions: [
          { id: 'panorama', label: 'Panorama (turned in place)' },
          { id: 'scans', label: 'Flat (scans, drone)' },
          { id: 'cancel', label: 'Cancel' },
        ],
      })
      .pipe(
        filter((a): a is 'panorama' | 'scans' => a === 'panorama' || a === 'scans'),
        switchMap((mode) => this.http.post('/api/stitch', { ids, mode })),
      )
      .subscribe({ error: (e) => this.notices.show(errorText(e), 'error') })
  }

  private deleteRejected() {
    const rejected = this.library.visible().filter((p) => p.flag < 0)
    if (!rejected.length) return
    const many = rejected.length > 1
    this.confirm
      .ask({
        title: `Delete ${rejected.length} rejected photo${many ? 's' : ''}?`,
        message:
          'They go to the Recycle Bin together with their sidecars, so they can still be restored from there. Only photos in this view that are flagged as rejected are touched.',
        actions: [
          { id: 'delete', label: 'Move to Recycle Bin' },
          { id: 'cancel', label: 'Cancel' },
        ],
      })
      .pipe(
        filter((a) => a === 'delete'),
        switchMap(() =>
          this.http.post<{ trashed: number; failed: { name: string; error: string }[] }>(
            '/api/photos/trash-rejected',
            { ids: rejected.map((p) => p.id) },
          ),
        ),
      )
      .subscribe({
        next: (r) =>
          this.notices.show(
            r.failed.length
              ? `Moved ${r.trashed} to the Recycle Bin; ${r.failed.length} failed: ${r.failed[0].error}`
              : `Moved ${r.trashed} rejected photo${r.trashed === 1 ? '' : 's'} to the Recycle Bin.`,
            r.failed.length ? 'error' : 'info',
          ),
        error: (e) => this.notices.show(errorText(e), 'error'),
      })
  }

  constructor() {
    this.undo.register()
    this.actions.register()
    this.marks.register()
    this.develop.register()

    // Export progress: a notice when one finishes, with the way to its folder.
    this.events.events$.pipe(takeUntilDestroyed()).subscribe((e) => {
      if (e.type !== 'export') return
      this.exporting.set(e.done < e.total ? e : null)
      if (e.done === e.total)
        this.notices.show(
          e.failed.length
            ? `Exported ${e.total - e.failed.length} of ${e.total}; ${e.failed.length} failed: ${e.failed[0]}`
            : `Exported ${e.total} photo${e.total > 1 ? 's' : ''}.`,
          e.failed.length ? 'error' : 'info',
          { label: 'Show in folder', run: () => this.http.post('/api/export/reveal', {}).subscribe() },
        )
    })

    // Stitching: the status bar while it runs, then the panorama to open (or why it couldn't be made).
    this.events.events$.pipe(takeUntilDestroyed()).subscribe((e) => {
      if (e.type !== 'stitch') return
      const what = MERGES[e.mode ?? ''] ?? { running: 'Stitching', done: 'The panorama' }
      this.stitching.set(e.state === 'running' ? { label: what.running, count: e.count ?? 2 } : null)
      if (e.state === 'failed') this.notices.show(e.error ?? "That didn't work.", 'error')
      if (e.state === 'done') {
        const id = e.photoId
        this.notices.show(
          `${what.done} is ready (in yape-derived, next to the photos).${e.note ? ' ' + e.note : ''}`,
          'info',
          id == null
            ? undefined
            : {
                label: 'Open',
                run: () => {
                  const p = this.library.photos().find((x) => x.id === id)
                  if (p) this.openSingle(p)
                },
              },
        )
      }
    })

    // The culling keys act on whatever is in front.
    effect(() => {
      const mode = this.mode()
      untracked(() =>
        this.marks.target.set(
          mode === 'photo'
            ? {
                ids: () => (this.photoView()?.photo() ? [this.photoView()!.photo()!.id] : []),
                current: () => this.photoView()?.photo() ?? null,
                advance: () => this.photoView()?.advance(),
              }
            : mode === 'survey'
              ? {
                  ids: () => (this.survey()?.focused() ? [this.survey()!.focused()!.id] : []),
                  current: () => this.survey()?.focused() ?? null,
                  advance: () => this.survey()?.advance(),
                }
              : {
                  ids: () => this.grid()?.targetIds() ?? [],
                  current: () => this.grid()?.focused() ?? null,
                  advance: () => this.grid()?.advance(),
                },
        ),
      )
    })

    // Another folder picked in the sidebar while a photo or survey is open: that view is gone, show the grid.
    effect(() => {
      this.viewKey()
      untracked(() => {
        if (this.mode() !== 'grid') this.show(null)
      })
    })

    const inGrid = () => this.mode() === 'grid' && !!this.grid()
    this.commands.register(
      {
        id: 'view.survey',
        label: 'Survey the selection side by side',
        group: 'View',
        shortcut: 'N',
        when: () => inGrid() && this.grid()!.selected().size > 1,
        run: () => {
          const sel = this.grid()!.selected()
          const ids = this.library
            .shown()
            .filter((p) => sel.has(p.id))
            .map((p) => p.id)
          this.openSurvey(ids, this.grid()!.focused()?.id ?? null, `${ids.length} selected`)
        },
      },
      {
        id: 'view.stack',
        label: 'Expand / collapse the burst',
        group: 'View',
        icon: 'collection',
        shortcut: 'S',
        when: () => inGrid() && !!this.grid()!.focused()?.burst,
        run: () => {
          const p = this.grid()!.focused()!
          this.library.toggleBurst(p.burst!.id)
          queueMicrotask(() => this.grid()?.focusPhoto(p.id))
        },
      },
      {
        id: 'nav.back',
        label: 'Back',
        group: 'View',
        icon: 'back',
        shortcut: 'Alt+ArrowLeft',
        run: () => history.back(),
      },
      {
        id: 'nav.forward',
        label: 'Forward',
        group: 'View',
        shortcut: 'Alt+ArrowRight',
        run: () => history.forward(),
      },
      {
        id: 'view.edit',
        label: 'Edit panel',
        group: 'Develop',
        icon: 'smart',
        shortcut: 'E',
        when: () => this.mode() !== 'survey' && !!this.marks.target()?.current(),
        run: () => {
          if (this.mode() === 'photo') this.photoView()?.toggleEdit()
          else {
            this.ui.update({ editPanel: true })
            this.openSingle(this.grid()!.focused()!)
          }
        },
      },
      {
        id: 'develop.export',
        label: 'Export…',
        group: 'Develop',
        icon: 'download',
        shortcut: 'Ctrl+Shift+E',
        when: () => (this.marks.target()?.ids().length ?? 0) > 0,
        run: () => this.exportDialog(this.marks.target()!.ids()),
      },
      {
        id: 'develop.stitch',
        label: 'Stitch a panorama from the selected photos…',
        group: 'Develop',
        icon: 'collection',
        when: () => (this.marks.target()?.ids().length ?? 0) >= 2,
        run: () => this.stitch(this.marks.target()!.ids()),
      },
      {
        id: 'develop.merge',
        label: 'Merge photos: HDR, long exposure, remove moving things, upscale…',
        group: 'Develop',
        icon: 'collection',
        when: () => (this.marks.target()?.ids().length ?? 0) >= 2,
        run: () => this.merge(this.marks.target()!.ids()),
      },
      {
        id: 'develop.exportAgain',
        label: 'Export again with the last settings',
        group: 'Develop',
        shortcut: 'Ctrl+E',
        when: () => (this.marks.target()?.ids().length ?? 0) > 0,
        run: () =>
          this.http
            .post('/api/export', { ids: this.marks.target()!.ids(), ...this.ui.state().export })
            .subscribe({ error: (e) => this.notices.show(errorText(e), 'error') }),
      },
      {
        id: 'develop.crop',
        label: 'Crop and rotate',
        group: 'Develop',
        icon: 'crop',
        shortcut: 'R',
        when: () => this.mode() !== 'survey' && !!this.marks.target()?.current(),
        run: () => {
          if (this.mode() === 'photo') this.photoView()?.crop()
          else {
            this.openSingle(this.grid()!.focused()!)
            setTimeout(() => this.photoView()?.crop())
          }
        },
      },
      {
        id: 'view.fullscreen',
        label: 'Full screen',
        group: 'View',
        icon: 'maximize',
        shortcut: 'F',
        when: () => this.mode() !== 'survey' && !!this.marks.target()?.current(),
        run: () => {
          if (this.mode() === 'photo') this.photoView()?.toggleFullscreen()
          else {
            this.openSingle(this.grid()!.focused()!)
            setTimeout(() => this.photoView()?.toggleFullscreen())
          }
        },
      },
      {
        id: 'view.filmstrip',
        label: 'Toggle filmstrip',
        group: 'View',
        shortcut: 'Shift+F',
        when: () => this.mode() === 'photo',
        run: () => this.ui.update({ filmstrip: !this.ui.state().filmstrip }),
      },
      {
        id: 'library.deleteRejected',
        label: 'Delete rejected photos…',
        group: 'Library',
        icon: 'trash',
        when: () => this.library.visible().some((p) => p.flag < 0),
        run: () => this.deleteRejected(),
      },
    )

    this.commands.register(
      {
        id: 'app.palette',
        label: 'Command palette',
        group: 'App',
        icon: 'command',
        shortcut: 'Ctrl+K',
        run: () => this.palette.open(),
      },
      {
        id: 'view.sidebar',
        label: 'Toggle sidebar',
        group: 'View',
        icon: 'sidebar',
        shortcut: 'Ctrl+B',
        run: () => this.ui.update({ sidebar: !this.ui.state().sidebar }),
      },
      {
        id: 'view.theme',
        label: 'Switch light / dark theme',
        group: 'View',
        icon: 'sun',
        run: () => this.ui.update({ theme: this.ui.state().theme === 'dark' ? 'light' : 'dark' }),
      },
      {
        id: 'app.mcp',
        label: 'MCP server for Claude…',
        group: 'App',
        icon: 'ai',
        run: () => this.dialog.open(McpDialog, { autoFocus: 'first-tabbable', restoreFocus: true }),
      },
      {
        id: 'app.claudeUndo',
        label: "Undo Claude's last change",
        group: 'App',
        icon: 'undo',
        when: () => !!this.claude.status()?.total,
        run: () => this.claude.undoLast(),
      },
      {
        id: 'app.checkUpdates',
        label: 'Check for updates',
        group: 'App',
        icon: 'refresh',
        when: () => !!this.updates.status()?.enabled,
        run: () => this.updates.check().subscribe((s) => s && this.updates.status.set(s)),
      },
      {
        id: 'app.restartToUpdate',
        label: 'Restart to update',
        group: 'App',
        icon: 'refresh',
        when: () => this.updates.status()?.state === 'ready',
        run: () => this.updates.restart().subscribe(),
      },
    )
  }
}
