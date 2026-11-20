import { CdkContextMenuTrigger, CdkMenu, CdkMenuItem } from '@angular/cdk/menu'
import { ChangeDetectionStrategy, Component, computed, inject } from '@angular/core'
import { Commands } from '../core/commands'
import { UiState } from '../core/ui-state'
import { Folder, Library } from '../library/library'
import { LibraryActions } from '../library/library-actions'
import { Icon } from '../ui/icon'

interface Node {
  key: string
  folder: Folder
  dir: string
  name: string
  depth: number
  /** Photos in this sub-folder and everything below it. */
  count: number
  hasChildren: boolean
}

/** The folder tree of one library folder: its sub-folders that hold photos, counts summed per branch. */
function treeOf(folder: Folder, expanded: Set<string>): Node[] {
  const counts = new Map<string, number>()
  const children = new Map<string, Set<string>>()
  for (const d of folder.dirs) {
    const parts = d.path ? d.path.split('/') : []
    // Every ancestor (including the folder itself, '') gets this sub-folder's photos added.
    for (let i = 0; i <= parts.length; i++) {
      const path = parts.slice(0, i).join('/')
      counts.set(path, (counts.get(path) ?? 0) + d.count)
      if (i < parts.length) {
        const child = parts.slice(0, i + 1).join('/')
        if (!children.has(path)) children.set(path, new Set())
        children.get(path)!.add(child)
      }
    }
  }
  const out: Node[] = []
  const walk = (dir: string, depth: number) => {
    const key = `${folder.id}:${dir}`
    const kids = [...(children.get(dir) ?? [])].sort((a, b) =>
      a.localeCompare(b, undefined, { numeric: true }),
    )
    out.push({
      key,
      folder,
      dir,
      name: dir ? dir.slice(dir.lastIndexOf('/') + 1) : folder.name,
      depth,
      count: counts.get(dir) ?? 0,
      hasChildren: kids.length > 0,
    })
    if (expanded.has(key)) for (const k of kids) walk(k, depth + 1)
  }
  walk('', 0)
  return out
}

/**
 * All photos, then the folder tree (docs/ui.md §2). Collections and smart filters come with Organizing.
 * Right-click a folder for rescan / show in file manager / remove.
 */
@Component({
  selector: 'y-sidebar',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [Icon, CdkContextMenuTrigger, CdkMenu, CdkMenuItem],
  host: { class: 'flex w-60 shrink-0 flex-col overflow-y-auto border-r border-line bg-bg py-2' },
  template: `
    <button class="row mx-2 mb-2" [class.active]="view().folderId === null" (click)="show(null, '')">
      <y-icon name="photos" [size]="14" class="text-muted" />
      <span class="flex-1 truncate text-left">All photos</span>
    </button>

    <div class="flex h-7 items-center px-3 text-[11.5px] font-medium tracking-wide text-muted uppercase">
      <span class="flex-1">Folders</span>
      <button
        class="icon-btn h-6 w-6 normal-case"
        [title]="commands.tooltip('library.addFolder')"
        (click)="actions.addFolder()"
      >
        <y-icon name="plus" [size]="14" />
      </button>
    </div>

    @for (n of nodes(); track n.key) {
      <button
        class="row mx-2"
        [class.active]="view().folderId === n.folder.id && view().dir === n.dir"
        [style.padding-left.px]="8 + n.depth * 14"
        [title]="n.dir ? n.folder.path + '/' + n.dir : n.folder.path"
        (click)="show(n.folder.id, n.dir)"
        (dblclick)="n.hasChildren && toggle(n.key)"
        [cdkContextMenuTriggerFor]="menu"
        [cdkContextMenuTriggerData]="{ $implicit: n }"
      >
        <span
          class="chev"
          [class.invisible]="!n.hasChildren"
          (click)="$event.stopPropagation(); toggle(n.key)"
          [attr.aria-label]="expanded().has(n.key) ? 'Collapse' : 'Expand'"
        >
          <y-icon [name]="expanded().has(n.key) ? 'chevron-down' : 'chevron-right'" [size]="12" />
        </span>
        <y-icon name="folder" [size]="14" class="text-muted" />
        <span class="flex-1 truncate text-left">{{ n.name }}</span>
        @if (n.depth === 0 && n.folder.scan; as s) {
          <span class="count text-accent" title="Scanning">{{ s.done }}/{{ s.total }}</span>
        } @else {
          <span class="count">{{ n.count }}</span>
        }
      </button>
    } @empty {
      <p class="px-3 pt-0.5 pb-2 text-[12px] leading-snug text-faint">
        No folders yet.
        <button class="text-accent hover:underline" (click)="actions.addFolder()">Add one</button>
      </p>
    }

    <ng-template #menu let-n>
      <div class="menu" cdkMenu>
        <button class="menu-item" cdkMenuItem (cdkMenuItemTriggered)="actions.rescan(n.folder)">
          Rescan
        </button>
        <button class="menu-item" cdkMenuItem (cdkMenuItemTriggered)="actions.reveal(n.folder, n.dir)">
          Show in file manager
        </button>
        @if (n.depth === 0) {
          <div class="menu-sep"></div>
          <button class="menu-item" cdkMenuItem (cdkMenuItemTriggered)="actions.remove(n.folder)">
            Remove from yape…
          </button>
        }
      </div>
    </ng-template>
  `,
  styles: `
    .row {
      display: flex;
      align-items: center;
      gap: 6px;
      height: 26px;
      padding: 0 8px;
      border-radius: 4px;
      color: var(--fg);
      cursor: default;
    }
    .row:hover {
      background: var(--bg-hover);
    }
    .row.active {
      background: var(--bg-selected);
    }
    .chev {
      display: inline-flex;
      width: 14px;
      color: var(--fg-faint);
    }
    .count {
      font-size: 11.5px;
      color: var(--fg-faint);
    }
  `,
})
export class Sidebar {
  protected readonly commands = inject(Commands)
  protected readonly actions = inject(LibraryActions)
  private readonly library = inject(Library)
  private readonly ui = inject(UiState)

  protected readonly view = this.library.view
  protected readonly expanded = computed(() => new Set(this.ui.state().expanded))
  protected readonly nodes = computed(() => {
    const expanded = this.expanded()
    return this.library.folders().flatMap((f) => treeOf(f, expanded))
  })

  protected show(folderId: number | null, dir: string) {
    this.library.show({ folderId, dir })
  }

  protected toggle(key: string) {
    const set = new Set(this.ui.state().expanded)
    if (!set.delete(key)) set.add(key)
    this.ui.update({ expanded: [...set] })
  }
}
