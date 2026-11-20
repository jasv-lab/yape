import { HttpClient } from '@angular/common/http'
import { inject, Injectable, signal } from '@angular/core'
import { Commands } from '../core/commands'
import { UiState } from '../core/ui-state'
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

interface UndoEntry {
  label: string
  before: PhotoMarks[]
}

const LABEL_KEYS: [string, Label][] = [
  ['6', 'Red'],
  ['7', 'Yellow'],
  ['8', 'Green'],
  ['9', 'Blue'],
]

/**
 * Pick / reject / stars / color labels (docs/ui.md §3): applied at once on screen, saved through
 * /api/marks, undoable (Ctrl+Z / Ctrl+Y) — the backend answers with the marks before the change, and undo
 * simply sends those back.
 */
@Injectable({ providedIn: 'root' })
export class Marks {
  private readonly http = inject(HttpClient)
  private readonly library = inject(Library)
  private readonly commands = inject(Commands)
  private readonly notices = inject(Notices)
  private readonly ui = inject(UiState)

  readonly target = signal<CullTarget | null>(null)
  private readonly undoStack: UndoEntry[] = []
  private readonly redoStack: UndoEntry[] = []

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
      {
        id: 'edit.undo',
        label: 'Undo',
        group: 'Edit',
        shortcut: 'Ctrl+Z',
        when: () => this.undoStack.length > 0,
        run: () => this.undo(),
      },
      {
        id: 'edit.redo',
        label: 'Redo',
        group: 'Edit',
        shortcut: 'Ctrl+Y',
        also: ['Ctrl+Shift+Z'],
        when: () => this.redoStack.length > 0,
        run: () => this.redo(),
      },
    )
  }

  /** Applies a mark to the current target; auto-advances when it's one photo and the setting is on. */
  mark(label: string, patch: MarkPatch, advance = true) {
    const target = this.target()
    const ids = target?.ids() ?? []
    if (!ids.length) return
    this.apply(label, ids, patch, this.undoStack)
    this.redoStack.length = 0
    if (advance && ids.length === 1 && this.ui.state().autoAdvance) target!.advance()
  }

  private apply(label: string, ids: number[], patch: MarkPatch, pushTo: UndoEntry[]) {
    // Optimistic: the grid shows it now; the backend's answer (and its event) confirm it.
    const byId = new Map(this.library.photos().map((p) => [p.id, p]))
    const previous = ids.map((id) => byId.get(id)).filter((p): p is Photo => !!p)
    this.library.applyMarks(
      previous.map((p) => ({
        id: p.id,
        rating: patch.rating ?? p.rating,
        flag: patch.flag ?? p.flag,
        label: patch.label === undefined ? p.label : patch.label || null,
      })),
    )
    this.send([{ ids, ...patch }], label, pushTo, previous)
  }

  private send(
    changes: (MarkPatch & { ids: number[] })[],
    label: string,
    pushTo: UndoEntry[],
    previous: PhotoMarks[],
  ) {
    this.http.post<{ before: PhotoMarks[]; after: PhotoMarks[] }>('/api/marks', { changes }).subscribe({
      next: ({ before, after }) => {
        pushTo.push({ label, before })
        if (pushTo.length > 200) pushTo.shift()
        this.library.applyMarks(after)
      },
      error: (e) => {
        this.library.applyMarks(previous.map(({ id, rating, flag, label }) => ({ id, rating, flag, label })))
        this.notices.show(`Couldn't save: ${errorText(e)}`, 'error')
      },
    })
  }

  undo() {
    this.restore(this.undoStack.pop(), this.redoStack, 'Undid')
  }

  redo() {
    this.restore(this.redoStack.pop(), this.undoStack, 'Redid')
  }

  /** Puts the marks back as they were before an entry, and files the reverse on the other stack. */
  private restore(entry: UndoEntry | undefined, pushTo: UndoEntry[], verb: string) {
    if (!entry) return
    const now = new Map(this.library.photos().map((p) => [p.id, p]))
    const previous = entry.before.map((b) => now.get(b.id) ?? b)
    this.library.applyMarks(entry.before)
    this.send(
      entry.before.map((b) => ({ ids: [b.id], rating: b.rating, flag: b.flag, label: b.label ?? '' })),
      entry.label,
      pushTo,
      previous,
    )
    this.notices.show(
      `${verb}: ${entry.label}${entry.before.length > 1 ? ` (${entry.before.length} photos)` : ''}`,
    )
  }
}
