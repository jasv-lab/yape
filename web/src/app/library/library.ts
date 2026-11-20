import { HttpClient, HttpErrorResponse } from '@angular/common/http'
import { computed, DestroyRef, inject, Injectable, signal } from '@angular/core'
import { takeUntilDestroyed, toObservable } from '@angular/core/rxjs-interop'
import {
  catchError,
  debounceTime,
  distinctUntilChanged,
  filter,
  map,
  merge,
  Observable,
  of,
  startWith,
  switchMap,
  throwError,
} from 'rxjs'
import { Events } from '../core/events'
import { withToken } from '../core/token'
import { Filters, LibraryView, UiState } from '../core/ui-state'

export interface Dir {
  path: string
  count: number
}

export interface Folder {
  id: number
  path: string
  name: string
  photoCount: number
  scannedAt: string | null
  dirs: Dir[]
  scan: { done: number; total: number } | null
}

export interface Photo {
  id: number
  folderId: number
  dir: string
  name: string
  format: 'jpeg' | 'tiff'
  width: number | null
  height: number | null
  takenAt: string | null
  camera: string | null
  lens: string | null
  iso: number | null
  exposure: string | null
  aperture: number | null
  focalLength: number | null
  fingerprint: string
  rating: number
  /** 1 pick, -1 reject, 0 none */
  flag: number
  label: Label | null
  /** The edit's hash ('' when untouched): part of image URLs, so an edit is a new URL. */
  recipeHash: string
  /** The size the edit comes out at (crop, quarter turns): what views size the photo by. */
  outWidth: number | null
  outHeight: number | null
  /** Its burst, if it's in one: id = the burst's first frame. */
  burst: { id: number; size: number; index: number; best: boolean } | null
  /** Culling hints from the analyzer (Culling/Bursts.cs). */
  hints: Hint[]
}

export type Label = 'Red' | 'Yellow' | 'Green' | 'Blue' | 'Purple'
export type Hint = 'soft' | 'clipped' | 'dark'
export interface PhotoMarks {
  id: number
  rating: number
  flag: number
  label: Label | null
}

/**
 * Folders and the photos of the current view (Library/ on the backend). Re-reads on the backend's events
 * — a scan finishing, a folder added from elsewhere — and on every reconnect.
 */
@Injectable({ providedIn: 'root' })
export class Library {
  private readonly http = inject(HttpClient)
  private readonly events = inject(Events)
  private readonly ui = inject(UiState)

  readonly folders = signal<Folder[]>([])
  readonly photos = signal<Photo[]>([])
  readonly loading = signal(true)
  /** Background thumbnail fill: null when idle. */
  readonly thumbs = signal<{ done: number; total: number } | null>(null)
  /** Background analysis (sharpness, clipping, bursts): null when idle. */
  readonly analysis = signal<{ done: number; total: number } | null>(null)
  /** Bursts shown expanded in the grid (by burst id); the rest show their cover only. */
  readonly expandedBursts = signal(new Set<number>())

  readonly view = computed(() => this.ui.state().view)
  readonly viewFolder = computed(() => this.folders().find((f) => f.id === this.view().folderId) ?? null)
  readonly scanning = computed(() => this.folders().filter((f) => f.scan))

  /** The view's photos: a sub-folder includes its own sub-folders. */
  readonly visible = computed(() => {
    const { dir } = this.view()
    const photos = this.photos()
    if (!dir) return photos
    return photos.filter((p) => p.dir === dir || p.dir.startsWith(dir + '/'))
  })

  readonly filters = computed(() => this.ui.state().filters)

  /** After the chip filters. */
  readonly filtered = computed(() => {
    const f = this.filters()
    return this.visible().filter(
      (p) =>
        (f.flag === 'all' ||
          (f.flag === 'picked' && p.flag > 0) ||
          (f.flag === 'unflagged' && p.flag === 0) ||
          (f.flag === 'rejected' && p.flag < 0) ||
          (f.flag === 'notRejected' && p.flag >= 0)) &&
        p.rating >= f.minRating &&
        (!f.label || p.label === f.label) &&
        (!f.hint || p.hints.includes(f.hint)),
    )
  })

  readonly filtering = computed(() => {
    const f = this.filters()
    return f.flag !== 'all' || f.minRating > 0 || !!f.label || !!f.hint
  })

  /**
   * What the grid shows: the filtered photos with each collapsed burst down to its cover — the suggested
   * frame (docs/ui.md §3). While a filter is on, every match shows: "soft" is there to find every soft
   * frame, not one per burst.
   */
  readonly shown = computed(() => {
    const expanded = this.expandedBursts()
    const photos = this.filtered()
    if (this.filtering()) return photos
    const cover = new Map<number, number>()
    for (const p of photos) {
      if (!p.burst || expanded.has(p.burst.id)) continue
      const current = cover.get(p.burst.id)
      if (current === undefined || p.burst.best) cover.set(p.burst.id, p.id)
    }
    return photos.filter((p) => !p.burst || expanded.has(p.burst.id) || cover.get(p.burst.id) === p.id)
  })

  /** The frames of a burst (after the filters), in capture order. */
  burstOf(burstId: number): Photo[] {
    return this.filtered().filter((p) => p.burst?.id === burstId)
  }

  toggleBurst(burstId: number) {
    this.expandedBursts.update((s) => {
      const next = new Set(s)
      if (!next.delete(burstId)) next.add(burstId)
      return next
    })
  }

  /** Marks changed (here, by an undo, or by another client): update the photos in place. */
  applyMarks(marks: PhotoMarks[]) {
    const byId = new Map(marks.map((m) => [m.id, m]))
    this.photos.update((ps) =>
      ps.map((p) => {
        const m = byId.get(p.id)
        return m && (m.rating !== p.rating || m.flag !== p.flag || m.label !== p.label)
          ? { ...p, rating: m.rating, flag: m.flag, label: m.label }
          : p
      }),
    )
  }

  /** Edits changed: the photos get their new hash, so their thumbnails reload as edited. */
  applyRecipes(changes: { id: number; hash: string; outWidth?: number; outHeight?: number }[]) {
    const byId = new Map(changes.map((c) => [c.id, c]))
    this.photos.update((ps) =>
      ps.map((p) => {
        const c = byId.get(p.id)
        if (!c || (c.hash === p.recipeHash && c.outWidth === p.outWidth)) return p
        return {
          ...p,
          recipeHash: c.hash,
          outWidth: c.outWidth || p.width,
          outHeight: c.outHeight || p.height,
        }
      }),
    )
  }

  setFilters(patch: Partial<Filters>) {
    this.ui.update({ filters: { ...this.filters(), ...patch } })
  }

  constructor() {
    const destroy = inject(DestroyRef)
    const events$ = this.events.events$

    // Scan progress goes straight into the folder list; everything else means "read again".
    events$.pipe(takeUntilDestroyed(destroy)).subscribe((e) => {
      if (e.type === 'scan')
        this.folders.update((fs) =>
          fs.map((f) => (f.id === e.folderId ? { ...f, scan: { done: e.done, total: e.total } } : f)),
        )
      if (e.type === 'thumbs') this.thumbs.set(e.done >= e.total ? null : { done: e.done, total: e.total })
      if (e.type === 'analysis')
        this.analysis.set(e.done >= e.total ? null : { done: e.done, total: e.total })
      if (e.type === 'marks') this.applyMarks(e.photos)
      if (e.type === 'recipes') this.applyRecipes(e.photos)
    })

    merge(
      this.events.connected$,
      events$.pipe(filter((e) => e.type === 'folders' || e.type === 'photos')),
      toObservable(this.ui.loaded).pipe(filter(Boolean)),
    )
      .pipe(
        debounceTime(100),
        switchMap(() => this.http.get<Folder[]>('/api/folders').pipe(catchError(() => of(null)))),
        takeUntilDestroyed(destroy),
      )
      .subscribe((folders) => {
        if (!folders) return
        this.folders.set(folders)
        // The folder being viewed was removed: back to everything.
        const id = this.view().folderId
        if (id !== null && !folders.some((f) => f.id === id)) this.show({ folderId: null, dir: '' })
      })

    // Photos of the view's folder (or all): on a view change, and when that folder's photos changed.
    const folderId$ = toObservable(
      computed(() => (this.ui.loaded() ? this.view().folderId : undefined)),
    ).pipe(
      filter((id): id is number | null => id !== undefined),
      distinctUntilChanged(),
    )
    folderId$
      .pipe(
        switchMap((id) =>
          merge(
            this.events.connected$,
            events$.pipe(filter((e) => e.type === 'photos' && (id === null || e.folderId === id))),
          ).pipe(
            debounceTime(150),
            startWith(null),
            switchMap(() => {
              const params = id === null ? '' : `?folderId=${id}`
              return this.http.get<Photo[]>(`/api/photos${params}`).pipe(catchError(() => of(null)))
            }),
            map((photos) => ({ id, photos })),
          ),
        ),
        takeUntilDestroyed(destroy),
      )
      .subscribe(({ photos }) => {
        if (photos) this.photos.set(photos)
        this.loading.set(false)
      })
  }

  show(view: LibraryView) {
    if (view.folderId !== this.view().folderId) {
      this.loading.set(true)
      this.photos.set([])
    }
    this.ui.update({ view })
  }

  /**
   * The OS folder dialog (in the desktop window). Without a window (headless dev), asks for a path.
   * Emits the added folder, or null when cancelled.
   */
  pickFolder(): Observable<Folder | null> {
    return this.http.post<Folder | null>('/api/folders/pick', {}).pipe(
      catchError((e: HttpErrorResponse) => {
        if (e.status !== 409) return throwError(() => e)
        const path = prompt('Folder to add (no window, so no folder dialog):')
        return path ? this.http.post<Folder>('/api/folders', { path }) : of(null)
      }),
      map((f) => f ?? null),
    )
  }

  remove(folderId: number): Observable<unknown> {
    return this.http.delete(`/api/folders/${folderId}`)
  }

  rescan(folderId: number): Observable<unknown> {
    return this.http.post(`/api/folders/${folderId}/rescan`, {})
  }

  reveal(folderId: number, dir: string): Observable<unknown> {
    return this.http.post(`/api/folders/${folderId}/reveal?dir=${encodeURIComponent(dir)}`, {})
  }

  thumbUrl(photo: Photo, size: 480 | 1600): string {
    return withToken(`/img/thumb/${photo.id}?s=${size}&v=${photo.fingerprint}${photo.recipeHash}`)
  }

  /** As shot, without the edit: before / after. */
  originalUrl(photo: Photo): string {
    return withToken(`/img/thumb/${photo.id}?s=1600&original=true&v=${photo.fingerprint}`)
  }

  /** Full resolution, for the 100 % view. */
  fullUrl(photo: Photo): string {
    return withToken(`/img/full/${photo.id}?v=${photo.fingerprint}${photo.recipeHash}`)
  }
}

/** A readable error message from a failed request. */
export function errorText(e: unknown): string {
  if (e instanceof HttpErrorResponse) return (e.error as { error?: string } | null)?.error ?? e.message
  return String(e)
}
