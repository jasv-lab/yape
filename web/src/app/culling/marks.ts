import { HttpClient } from '@angular/common/http'
import { inject, Injectable, signal } from '@angular/core'
import { Commands } from '../core/commands'
import { UiState } from '../core/ui-state'
import { Undo } from '../core/undo'
import { errorText, Label, Library, Photo, PhotoMarks } from '../library/library'
import { Notices } from '../ui/notices'

export interface MarkPatch {
  rating?: number
  flag?: number
  /** '' clears */
  label?: Label | ''
}

/**
 * Who the culling keys act on, and what "next" means — set by whichever view is in front (grid, photo
 * view, survey).
 */
export interface CullTarget {
  /** The photos a key applies to: the selection, or the one in focus. */
  ids(): number[]
  /** The one in focus (labels toggle against it). */
  current(): Photo | null
  /** Auto-advance: on to the next photo. */
  advance(): void
}

const LABEL_KEYS: [string, Label][] = [
  ['6', 'Red'],
  ['7', 'Yellow'],
  ['8', 'Green'],
  ['9', 'Blue'],
]

/**
 * Pick / reject / stars / color labels (docs/ui.md §3): applied at once on screen, saved through
 * /api/marks, undoable (Ctrl+Z / Ctrl+Y) through the shared undo history: an entry holds the marks before
 * and after, and undo / redo just send one or the other.
 */
@Injectable({ providedIn: 'root' })
export class Marks {
  private readonly http = inject(HttpClient)
  private readonly library = inject(Library)
  private readonly commands = inject(Commands)
  private readonly notices = inject(Notices)
  private readonly ui = inject(UiState)

  private readonly undo = inject(Undo)

  readonly target = signal<CullTarget | null>(null)

  register() {
    const has = () => (this.target()?.ids().length ?? 0) > 0
    const mark =
      (label: string, patch: MarkPatch, advance = true) =>
      () =>
        this.mark(label, patch, advance)
    this.commands.register(
      {
        id: 'cull.pick',
        label: 'Pick',
        group: 'Culling',
        shortcut: 'P',
        when: has,
        run: mark('Pick', { flag: 1 }),
      },
      {
        id: 'cull.reject',
        label: 'Reject',
        group: 'Culling',
        shortcut: 'X',
        when: has,
        run: mark('Reject', { flag: -1 }),
      },
      {
        id: 'cull.unflag',
        label: 'Unflag',
        group: 'Culling',
        shortcut: 'U',
        when: has,
        run: mark('Unflag', { flag: 0 }),
      },
      {
        id: 'cull.pickStay',
        label: 'Pick and stay',
        group: 'Culling',
        shortcut: 'Shift+P',
        when: has,
        run: mark('Pick', { flag: 1 }, false),
      },
      {
        id: 'cull.rejectStay',
        label: 'Reject and stay',
        group: 'Culling',
        shortcut: 'Shift+X',
        when: has,
        run: mark('Reject', { flag: -1 }, false),
      },
      ...[0, 1, 2, 3, 4, 5].map((n) => ({
        id: `cull.rate${n}`,
        label: n ? `Rate ${'★'.repeat(n)}` : 'Clear stars',
        group: 'Culling',
        icon: 'star' as const,
        shortcut: String(n),
        when: has,
        run: mark(n ? `${n} stars` : 'Clear stars', { rating: n }),
      })),
      ...LABEL_KEYS.map(([key, label]) => ({
        id: `cull.label${label}`,
        label: `Label ${label.toLowerCase()} (again: clear)`,
        group: 'Culling',
        shortcut: key,
        when: has,
        // Lightroom's habit: the label key toggles.
        run: () =>
          this.mark(
            `${label} label`,
            { label: this.target()?.current()?.label === label ? '' : label },
            false,
          ),
      })),
      {
        id: 'cull.labelPurple',
        label: 'Label purple (again: clear)',
        group: 'Culling',
        when: has,
        run: () =>
          this.mark(
            'Purple label',
            { label: this.target()?.current()?.label === 'Purple' ? '' : 'Purple' },
            false,
          ),
      },
      {
        id: 'cull.autoAdvance',
        label: 'Toggle auto-advance after flag or rating',
        group: 'Culling',
        run: () => this.ui.update({ autoAdvance: !this.ui.state().autoAdvance }),
      },
    )
  }

  /** Applies a mark to the current target; auto-advances when it's one photo and the setting is on. */
  mark(label: string, patch: MarkPatch, advance = true) {
    const target = this.target()
    const ids = target?.ids() ?? []
    if (!ids.length) return
    const byId = new Map(this.library.photos().map((p) => [p.id, p]))
    const before = ids
      .map((id) => byId.get(id))
      .filter((p): p is Photo => !!p)
      .map(({ id, rating, flag, label }) => ({ id, rating, flag, label }))
    const after = before.map((p) => ({
      ...p,
      rating: patch.rating ?? p.rating,
      flag: patch.flag ?? p.flag,
      label: patch.label === undefined ? p.label : patch.label || null,
    }))
    const name = ids.length > 1 ? `${label} (${ids.length} photos)` : label
    this.set(after, before)
    this.undo.push({ label: name, undo: () => this.set(before, after), redo: () => this.set(after, before) })
    if (advance && ids.length === 1 && this.ui.state().autoAdvance) target!.advance()
  }

  /**
   * Shows `marks` at once (optimistic) and saves them; if saving fails, puts `fallback` back. Each photo
   * is sent with all three values, so an undo restores exactly what was there.
   */
  private set(marks: PhotoMarks[], fallback: PhotoMarks[]) {
    if (!marks.length) return
    this.library.applyMarks(marks)
    const changes = marks.map((m) => ({ ids: [m.id], rating: m.rating, flag: m.flag, label: m.label ?? '' }))
    this.http.post<{ after: PhotoMarks[] }>('/api/marks', { changes }).subscribe({
      next: ({ after }) => this.library.applyMarks(after),
      error: (e) => {
        this.library.applyMarks(fallback)
        this.notices.show(`Couldn't save: ${errorText(e)}`, 'error')
      },
    })
  }
}
