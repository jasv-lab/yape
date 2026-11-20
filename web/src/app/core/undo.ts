import { inject, Injectable } from '@angular/core'
import { Commands } from './commands'
import { Notices } from '../ui/notices'

export interface UndoEntry {
  /** What it did, for the "Undid: …" notice ("3 stars", "Exposure"). */
  label: string
  undo(): void
  redo(): void
}

const LIMIT = 200

/**
 * One undo history for everything you change (docs/ui.md §1): marks, edits, pasted edits. Ctrl+Z / Ctrl+Y.
 * Each entry knows both directions — the change itself already happened when it's pushed.
 */
@Injectable({ providedIn: 'root' })
export class Undo {
  private readonly commands = inject(Commands)
  private readonly notices = inject(Notices)
  private readonly done: UndoEntry[] = []
  private readonly undone: UndoEntry[] = []

  register() {
    this.commands.register(
      {
        id: 'edit.undo',
        label: 'Undo',
        group: 'Edit',
        shortcut: 'Ctrl+Z',
        when: () => this.done.length > 0,
        run: () => this.undo(),
      },
      {
        id: 'edit.redo',
        label: 'Redo',
        group: 'Edit',
        shortcut: 'Ctrl+Y',
        also: ['Ctrl+Shift+Z'],
        when: () => this.undone.length > 0,
        run: () => this.redo(),
      },
    )
  }

  push(entry: UndoEntry) {
    this.done.push(entry)
    if (this.done.length > LIMIT) this.done.shift()
    this.undone.length = 0
  }

  undo() {
    const e = this.done.pop()
    if (!e) return
    e.undo()
    this.undone.push(e)
    this.notices.show(`Undid: ${e.label}`)
  }

  redo() {
    const e = this.undone.pop()
    if (!e) return
    e.redo()
    this.done.push(e)
    this.notices.show(`Redid: ${e.label}`)
  }
}
