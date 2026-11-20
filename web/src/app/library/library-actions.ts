import { inject, Injectable } from '@angular/core'
import { filter, switchMap } from 'rxjs'
import { Commands } from '../core/commands'
import { UiState } from '../core/ui-state'
import { Confirm } from '../ui/confirm-dialog'
import { Notices } from '../ui/notices'
import { errorText, Folder, Library } from './library'

export const THUMB_SIZES = [100, 140, 180, 240, 320, 420]

/** Library commands (registry: palette, shortcuts, menus) and the actions behind the sidebar's buttons. */
@Injectable({ providedIn: 'root' })
export class LibraryActions {
  private readonly library = inject(Library)
  private readonly commands = inject(Commands)
  private readonly ui = inject(UiState)
  private readonly confirm = inject(Confirm)
  private readonly notices = inject(Notices)

  register() {
    const current = () => this.library.viewFolder()
    this.commands.register(
      {
        id: 'library.addFolder',
        label: 'Add folder…',
        group: 'Library',
        icon: 'folder-plus',
        shortcut: 'Ctrl+O',
        run: () => this.addFolder(),
      },
      {
        id: 'library.rescan',
        label: 'Rescan folder',
        group: 'Library',
        icon: 'refresh',
        when: () => !!current(),
        run: () => this.rescan(current()!),
      },
      {
        id: 'library.reveal',
        label: 'Show folder in file manager',
        group: 'Library',
        icon: 'folder',
        when: () => !!current(),
        run: () => this.reveal(current()!, this.library.view().dir),
      },
      {
        id: 'library.remove',
        label: 'Remove folder from yape…',
        group: 'Library',
        icon: 'x',
        when: () => !!current(),
        run: () => this.remove(current()!),
      },
      {
        id: 'view.allPhotos',
        label: 'Show all photos',
        group: 'View',
        icon: 'photos',
        run: () => this.library.show({ folderId: null, dir: '' }),
      },
      {
        id: 'view.thumbsLarger',
        label: 'Larger thumbnails',
        group: 'View',
        icon: 'plus',
        shortcut: '=',
        run: () => this.resize(1),
      },
      {
        id: 'view.thumbsSmaller',
        label: 'Smaller thumbnails',
        group: 'View',
        icon: 'minus',
        shortcut: '-',
        run: () => this.resize(-1),
      },
    )
  }

  addFolder() {
    this.library.pickFolder().subscribe({
      next: (f) => {
        if (!f) return
        this.library.show({ folderId: f.id, dir: '' })
        this.notices.show(`Added ${f.path} — scanning.`)
      },
      error: (e) => this.notices.show(errorText(e), 'error'),
    })
  }

  rescan(f: Folder) {
    this.library.rescan(f.id).subscribe({ error: (e) => this.notices.show(errorText(e), 'error') })
  }

  reveal(f: Folder, dir = '') {
    this.library.reveal(f.id, dir).subscribe({ error: (e) => this.notices.show(errorText(e), 'error') })
  }

  remove(f: Folder) {
    this.confirm
      .ask({
        title: `Remove ${f.name} from yape?`,
        message: `yape forgets this folder and what it knows about its ${f.photoCount} photos. The files on disk stay exactly as they are.`,
        actions: [
          { id: 'remove', label: 'Remove' },
          { id: 'cancel', label: 'Cancel' },
        ],
      })
      .pipe(
        filter((a) => a === 'remove'),
        switchMap(() => this.library.remove(f.id)),
      )
      .subscribe({ error: (e) => this.notices.show(errorText(e), 'error') })
  }

  /** One step along THUMB_SIZES: Ctrl+wheel in the grid, the - / = keys. */
  resize(step: 1 | -1) {
    const size = this.ui.state().thumbSize
    const i = THUMB_SIZES.findIndex((s) => s >= size)
    const next =
      THUMB_SIZES[Math.min(THUMB_SIZES.length - 1, Math.max(0, (i < 0 ? THUMB_SIZES.length - 1 : i) + step))]
    this.ui.update({ thumbSize: next })
  }
}
