import { HttpClient } from '@angular/common/http'
import { DestroyRef, Injectable, computed, inject, signal } from '@angular/core'
import { takeUntilDestroyed } from '@angular/core/rxjs-interop'
import { catchError, debounceTime, filter, map, of, startWith, switchMap, tap } from 'rxjs'
import { errorText } from '../library/library'
import { Notices } from '../ui/notices'
import { Events } from './events'

export interface ClaudeChange {
  id: number
  at: string
  label: string
  photos: number
}

export interface ClaudeStatus {
  lastCall: string | null
  changes: ClaudeChange[]
  total: number
}

/** How long after its last tool call Claude still counts as "here" (the pill stays up). */
const PRESENT_MS = 15 * 60_000

/**
 * What Claude does over MCP this session (Mcp/ClaudeLog.cs): when it last called a tool, what it changed,
 * and undo of its most recent change. Feeds the Claude pill (docs/ui.md §7).
 */
@Injectable({ providedIn: 'root' })
export class Claude {
  private readonly http = inject(HttpClient)
  private readonly events = inject(Events)
  private readonly notices = inject(Notices)

  readonly status = signal<ClaudeStatus | null>(null)
  /** A tool call came in moments ago: the pill's dot pulses. */
  readonly working = signal(false)
  private readonly now = signal(Date.now())

  readonly present = computed(() => {
    const s = this.status()
    if (!s?.lastCall) return false
    return s.total > 0 || this.now() - Date.parse(s.lastCall) < PRESENT_MS
  })

  constructor() {
    const destroy = inject(DestroyRef)
    const claude$ = this.events.events$.pipe(
      filter((e) => e.type === 'claude'),
      map((e) => e as Extract<typeof e, { type: 'claude' }>),
    )

    // Re-read on every (re)connect; afterwards every event carries the whole (small) status.
    this.events.connected$
      .pipe(
        startWith(null),
        switchMap(() => this.http.get<ClaudeStatus>('/api/claude').pipe(catchError(() => of(null)))),
        takeUntilDestroyed(destroy),
      )
      .subscribe((s) => s && this.status.set(s))
    claude$.pipe(takeUntilDestroyed(destroy)).subscribe((e) => {
      this.status.set(e.status)
      this.now.set(Date.now())
    })

    // The dot pulses while tool calls keep coming, and settles 1.5 s after the last one.
    claude$
      .pipe(
        filter((e) => !!e.tool),
        tap(() => this.working.set(true)),
        debounceTime(1500),
        takeUntilDestroyed(destroy),
      )
      .subscribe(() => this.working.set(false))

    // Let "present" lapse without an event.
    const tick = setInterval(() => this.now.set(Date.now()), 60_000)
    destroy.onDestroy(() => clearInterval(tick))
  }

  /** Undoes Claude's most recent change (its marks or edits go back to what they were before). */
  undoLast() {
    this.http.post<{ undone: ClaudeChange }>('/api/claude/undo', {}).subscribe({
      next: (r) => this.notices.show(`Undone: ${r.undone.label}`),
      error: (e) => this.notices.show(errorText(e), 'error'),
    })
  }
}
