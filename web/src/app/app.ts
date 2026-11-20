import { ChangeDetectionStrategy, Component, computed, inject, viewChild } from '@angular/core'
import { Commands } from './core/commands'
import { UiState } from './core/ui-state'
import { Updates } from './core/updates'
import { Library } from './library/library'
import { LibraryActions, THUMB_SIZES } from './library/library-actions'
import { PhotoGrid } from './library/photo-grid'
import { Palette } from './palette/palette'
import { Sidebar } from './shell/sidebar'
import { StatusBar } from './shell/status-bar'
import { Icon } from './ui/icon'
import { NoticesHost } from './ui/notices'

/**
 * The window: top bar, sidebar, the main area (Grid now; Photo view and the Edit panel with the Library
 * and Develop modules) and the status bar. Layout per docs/ui.md §2.
 */
@Component({
  selector: 'app-root',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [Icon, Sidebar, StatusBar, PhotoGrid, NoticesHost],
  host: {
    class: 'flex h-full flex-col',
    '(window:keydown)': 'commands.handleKey($event)',
  },
  template: `
    <header class="flex h-10 shrink-0 items-center gap-2 border-b border-line bg-bg px-2">
      <button
        class="icon-btn"
        [title]="commands.tooltip('view.sidebar')"
        (click)="commands.execute('view.sidebar')"
      >
        <y-icon name="sidebar" />
      </button>
      <span class="min-w-0 truncate px-1 font-medium">{{ title() }}</span>

      <button
        class="mx-auto flex h-7 w-[min(420px,40vw)] items-center gap-2 rounded-md border border-line bg-sunken px-2.5 text-faint hover:border-line-strong hover:text-muted"
        (click)="commands.execute('app.palette')"
      >
        <y-icon name="search" [size]="14" />
        <span class="truncate">Search or run a command</span>
        <kbd class="ml-auto font-sans text-[11px]">Ctrl+K</kbd>
      </button>

      <!-- Right side: the Claude pill (docs/ui.md §7) arrives with the MCP module. -->
      <span class="w-[60px]"></span>
    </header>

    <div class="flex min-h-0 flex-1">
      @if (sidebar()) {
        <y-sidebar />
      }
      <main class="flex min-w-0 flex-1 flex-col bg-canvas">
        @if (library.folders().length === 0 && !library.loading()) {
          <div class="m-auto flex max-w-sm flex-col items-center gap-3 text-center">
            <y-icon name="photos" [size]="40" class="text-faint" />
            <h1 class="text-[15px] font-medium">No folders yet</h1>
            <p class="text-[12.5px] leading-relaxed text-muted">
              Add a folder of JPEGs or TIFFs. yape reads it where it is — nothing is imported or copied, and
              the originals are never written.
            </p>
            <button
              class="btn btn-primary mt-1"
              [title]="commands.tooltip('library.addFolder')"
              (click)="actions.addFolder()"
            >
              <y-icon name="folder-plus" [size]="14" />
              Add folder…
            </button>
          </div>
        } @else {
          <div
            class="flex h-9 shrink-0 items-center gap-3 border-b border-line bg-bg px-3 text-[12px] text-muted"
          >
            <!-- The chip filter bar (docs/ui.md §2) lands here with Culling. -->
            <span class="flex-1"></span>
            <y-icon name="minus" [size]="12" class="text-faint" />
            <input
              type="range"
              class="w-28 accent-[var(--accent)]"
              min="0"
              [max]="sizes.length - 1"
              step="1"
              [value]="sizeIndex()"
              (input)="setSize($any($event.target).valueAsNumber)"
              [title]="
                'Thumbnail size · ' +
                commands.tooltip('view.thumbsSmaller') +
                ' / ' +
                commands.tooltip('view.thumbsLarger')
              "
              aria-label="Thumbnail size"
            />
            <y-icon name="plus" [size]="12" class="text-faint" />
          </div>
          @if (library.visible().length) {
            <y-photo-grid [photos]="library.visible()" [size]="thumbSize()" />
          } @else {
            <p class="m-auto text-[12.5px] text-muted">{{ emptyText() }}</p>
          }
        }
      </main>
    </div>

    <y-status-bar [selected]="selectedCount()" />
    <y-notices />
  `,
})
export class App {
  protected readonly commands = inject(Commands)
  protected readonly library = inject(Library)
  protected readonly actions = inject(LibraryActions)
  private readonly palette = inject(Palette)
  private readonly ui = inject(UiState)
  private readonly updates = inject(Updates)
  private readonly grid = viewChild(PhotoGrid)

  protected readonly sizes = THUMB_SIZES
  protected readonly sidebar = computed(() => this.ui.state().sidebar)
  protected readonly thumbSize = computed(() => this.ui.state().thumbSize)
  protected readonly sizeIndex = computed(() => {
    const i = THUMB_SIZES.findIndex((s) => s >= this.thumbSize())
    return i < 0 ? THUMB_SIZES.length - 1 : i
  })
  protected readonly selectedCount = computed(() => this.grid()?.selected().size ?? 0)

  protected readonly title = computed(() => {
    const folder = this.library.viewFolder()
    if (!folder) return 'All photos'
    const dir = this.library.view().dir
    return dir ? `${folder.name} / ${dir.split('/').join(' / ')}` : folder.name
  })

  protected readonly emptyText = computed(() => {
    if (this.library.loading()) return 'Loading…'
    const folder = this.library.viewFolder()
    if (folder?.scan || (!folder && this.library.scanning().length)) return 'Scanning…'
    return folder ? 'No JPEGs or TIFFs in this folder.' : 'No photos yet.'
  })

  protected setSize(index: number) {
    this.ui.update({ thumbSize: THUMB_SIZES[index] })
  }

  constructor() {
    this.actions.register()
    this.commands.register(
      {
        id: 'app.palette',
        label: 'Command palette',
        group: 'App',
        icon: 'command',
        shortcut: 'Ctrl+K',
        run: () => this.palette.open(),
      },
      {
        id: 'view.sidebar',
        label: 'Toggle sidebar',
        group: 'View',
        icon: 'sidebar',
        shortcut: 'Ctrl+B',
        run: () => this.ui.update({ sidebar: !this.ui.state().sidebar }),
      },
      {
        id: 'view.theme',
        label: 'Switch light / dark theme',
        group: 'View',
        icon: 'sun',
        run: () => this.ui.update({ theme: this.ui.state().theme === 'dark' ? 'light' : 'dark' }),
      },
      {
        id: 'app.checkUpdates',
        label: 'Check for updates',
        group: 'App',
        icon: 'refresh',
        when: () => !!this.updates.status()?.enabled,
        run: () => this.updates.check().subscribe((s) => s && this.updates.status.set(s)),
      },
      {
        id: 'app.restartToUpdate',
        label: 'Restart to update',
        group: 'App',
        icon: 'refresh',
        when: () => this.updates.status()?.state === 'ready',
        run: () => this.updates.restart().subscribe(),
      },
    )
  }
}
