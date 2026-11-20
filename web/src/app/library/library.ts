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
import { LibraryView, UiState } from '../core/ui-state'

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
    return withToken(`/img/thumb/${photo.id}?s=${size}&v=${photo.fingerprint}`)
  }
}

/** A readable error message from a failed request. */
export function errorText(e: unknown): string {
  if (e instanceof HttpErrorResponse) return (e.error as { error?: string } | null)?.error ?? e.message
  return String(e)
}
