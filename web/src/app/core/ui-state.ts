import { HttpClient } from '@angular/common/http'
import { DestroyRef, effect, inject, Injectable, signal, untracked } from '@angular/core'
import { takeUntilDestroyed } from '@angular/core/rxjs-interop'
import { catchError, debounceTime, of, Subject, switchMap } from 'rxjs'

/** What the grid shows: every photo (folderId null), or one folder / sub-folder ('' = all of it). */
export interface LibraryView {
  folderId: number | null
  dir: string
}

export interface UiStateData {
  theme: 'dark' | 'light'
  sidebar: boolean
  view: LibraryView
  /** Grid cell size in CSS px. */
  thumbSize: number
  /** Sidebar tree nodes that are expanded: `${folderId}:${dir}`. */
  expanded: string[]
}

const DEFAULTS: UiStateData = {
  theme: 'dark',
  sidebar: true,
  view: { folderId: null, dir: '' },
  thumbSize: 180,
  expanded: [],
}

/**
 * Layout preferences, saved by the backend (Hosting/UiStateEndpoints.cs): the window's origin changes every
 * launch (random port), so localStorage wouldn't survive a restart. Loaded once, saved debounced.
 */
@Injectable({ providedIn: 'root' })
export class UiState {
  private readonly http = inject(HttpClient)
  private readonly save$ = new Subject<UiStateData>()

  readonly state = signal<UiStateData>(DEFAULTS)
  readonly loaded = signal(false)

  constructor() {
    this.http
      .get<Partial<UiStateData>>('/api/ui-state')
      .pipe(catchError(() => of({})))
      .subscribe((saved) => {
        this.state.set({ ...DEFAULTS, ...saved })
        this.loaded.set(true)
      })

    this.save$
      .pipe(
        debounceTime(400),
        switchMap((s) => this.http.put('/api/ui-state', s).pipe(catchError(() => of(null)))),
        takeUntilDestroyed(inject(DestroyRef)),
      )
      .subscribe()

    // Theme lives on <html> so overlays (palette, menus) outside the app root follow it too.
    effect(() => {
      document.documentElement.dataset['theme'] = this.state().theme
    })
  }

  update(patch: Partial<UiStateData>) {
    const next = { ...untracked(this.state), ...patch }
    this.state.set(next)
    if (untracked(this.loaded)) this.save$.next(next)
  }
}
