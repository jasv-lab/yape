import { Injectable } from '@angular/core'
import { Observable, repeat, retry, share, Subject, timer } from 'rxjs'
import { webSocket } from 'rxjs/webSocket'
import type { PhotoMarks } from '../library/library'
import type { ClaudeStatus } from './claude'
import { withToken } from './token'

export type ServerEvent =
  | { type: 'folders' }
  | { type: 'photos'; folderId: number }
  | { type: 'scan'; folderId: number; done: number; total: number }
  | { type: 'thumbs'; done: number; total: number }
  | { type: 'analysis'; done: number; total: number }
  | { type: 'marks'; photos: PhotoMarks[] }
  | { type: 'recipes'; photos: { id: number; hash: string; outWidth: number; outHeight: number }[] }
  | { type: 'export'; done: number; total: number; folder: string; failed: string[] }
  | {
      type: 'model'
      id: string
      name: string
      done: number
      total: number
      ready?: boolean
      error?: string
    }
  | {
      type: 'stitch'
      job: number
      state: 'running' | 'done' | 'failed'
      count?: number
      mode?: string
      photoId?: number | null
      error?: string
      note?: string | null
    }
  | { type: 'claude'; tool?: string; status: ClaudeStatus; touched?: Record<string, number> }

/**
 * The backend's notifications (Hosting/Events.cs) over the one WebSocket. Reconnects by itself; every
 * (re)connect is announced on `connected$`, so listeners re-read their state instead of trusting that
 * they saw every event.
 */
@Injectable({ providedIn: 'root' })
export class Events {
  private readonly opened = new Subject<void>()
  readonly connected$ = this.opened.asObservable()

  readonly events$: Observable<ServerEvent> = webSocket<ServerEvent>({
    url: withToken(`${location.protocol === 'https:' ? 'wss' : 'ws'}://${location.host}/ws`),
    openObserver: { next: () => this.opened.next() },
  }).pipe(
    // An error (backend restarting) and a clean close both mean: try again shortly.
    retry({ delay: () => timer(1500) }),
    repeat({ delay: () => timer(1500) }),
    share(),
  )
}
