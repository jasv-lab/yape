import { HttpClient, HttpErrorResponse } from '@angular/common/http'
import { DestroyRef, Injectable, inject, signal } from '@angular/core'
import { takeUntilDestroyed } from '@angular/core/rxjs-interop'
import { catchError, filter, map, Observable, of, switchMap, take } from 'rxjs'
import { errorText } from '../library/library'
import { Confirm } from '../ui/confirm-dialog'
import { Notices } from '../ui/notices'
import { Events } from './events'

export interface ModelStatus {
  id: string
  name: string
  size: number
  license: string
  source: string
  ready: boolean
  downloading: number | null
}

/**
 * The AI models behind subject and sky masks (Ai/Models.cs): downloaded once, only after you say yes, with the
 * progress in the status bar. `prepare` is the one door: it makes a photo's mask, asking for the model first
 * when it isn't there yet.
 */
@Injectable({ providedIn: 'root' })
export class AiModels {
  private readonly http = inject(HttpClient)
  private readonly events = inject(Events)
  private readonly confirm = inject(Confirm)
  private readonly notices = inject(Notices)

  /** A model being downloaded, for the status bar. */
  readonly downloading = signal<{ id: string; name: string; done: number; total: number } | null>(null)

  private readonly model$ = this.events.events$.pipe(
    filter((e) => e.type === 'model'),
    map((e) => e as Extract<typeof e, { type: 'model' }>),
  )

  constructor() {
    this.model$.pipe(takeUntilDestroyed(inject(DestroyRef))).subscribe((e) => {
      if (e.ready || e.error) this.downloading.set(null)
      else this.downloading.set({ id: e.id, name: e.name, done: e.done, total: e.total })
      if (e.error) this.notices.show(`Couldn't download ${e.name}: ${e.error}`, 'error')
      if (e.ready) this.notices.show(`${e.name} is ready.`)
    })
  }

  /** Makes sure photo `id` has its `kind` mask (seconds the first time). Emits true when it's there. */
  prepare(id: number, kind: 'subject' | 'sky' | 'depth'): Observable<boolean> {
    return this.http.post(`/api/develop/${id}/masks/${kind}`, {}).pipe(
      map(() => true),
      catchError((e: HttpErrorResponse) => {
        if (e.status !== 409 || !e.error?.model) {
          this.notices.show(`Couldn't make the mask: ${errorText(e)}`, 'error')
          return of(false)
        }
        return this.download(e.error.model as ModelStatus).pipe(
          switchMap((ok) => (ok ? this.prepare(id, kind) : of(false))),
        )
      }),
    )
  }

  /** Asks, then downloads the model; emits whether it's there now. */
  private download(m: ModelStatus): Observable<boolean> {
    const mb = Math.round(m.size / 1e6)
    return this.confirm
      .ask({
        title: `Download the ${m.name} model?`,
        message:
          `${mb} MB from Hugging Face, once. It finds the mask in your photos on this computer; nothing is ` +
          `uploaded. License: ${m.license} (${m.source}).`,
        actions: [
          { id: 'download', label: `Download ${mb} MB` },
          { id: 'cancel', label: 'Not now' },
        ],
      })
      .pipe(
        switchMap((a) => {
          if (a !== 'download') return of(false)
          return this.http.post<ModelStatus>(`/api/models/${m.id}/download`, {}).pipe(
            switchMap((s) =>
              s.ready
                ? of(true)
                : this.model$.pipe(
                    filter((e) => e.id === m.id && (!!e.ready || !!e.error)),
                    take(1),
                    map((e) => !!e.ready),
                  ),
            ),
            catchError((e) => {
              this.notices.show(`Couldn't download ${m.name}: ${errorText(e)}`, 'error')
              return of(false)
            }),
          )
        }),
      )
  }
}
