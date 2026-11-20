import { Dialog, DialogRef } from '@angular/cdk/dialog'
import { Overlay } from '@angular/cdk/overlay'
import {
  ChangeDetectionStrategy,
  Component,
  computed,
  ElementRef,
  inject,
  Injectable,
  signal,
  viewChild,
} from '@angular/core'
import { Command, Commands } from '../core/commands'
import { Icon } from '../ui/icon'
import { fuzzyMatch, highlight } from './fuzzy'

interface Item {
  command: Command
  score: number
  positions: number[]
}

/**
 * Ctrl+K: every command available right now, with its shortcut (docs/ui.md §1). Folders, collections and
 * photos join the list once the library exists.
 */
@Component({
  selector: 'y-palette',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [Icon],
  host: {
    class:
      'flex w-[600px] max-w-[92vw] flex-col overflow-hidden rounded-lg border border-line-strong bg-raised shadow-2xl',
  },
  template: `
    <div class="flex items-center gap-2 border-b border-line px-3">
      <y-icon name="search" [size]="15" class="text-faint" />
      <input
        #input
        class="h-11 min-w-0 flex-1 bg-transparent text-[14px] outline-none placeholder:text-faint"
        placeholder="Search commands"
        [value]="query()"
        (input)="query.set(input.value)"
        (keydown)="onKey($event)"
        spellcheck="false"
        autocomplete="off"
      />
    </div>
    <div #list class="max-h-[420px] overflow-y-auto py-1" role="listbox">
      @for (row of rows(); track row.key) {
        @if (row.header) {
          <div class="px-3 pt-2 pb-1 text-[11px] text-faint">{{ row.header }}</div>
        } @else if (row.item; as it) {
          <div
            class="item"
            role="option"
            [attr.data-index]="row.index"
            [attr.aria-selected]="row.index === active()"
            [class.active]="row.index === active()"
            (mousemove)="active.set(row.index!)"
            (click)="choose(it)"
          >
            <y-icon [name]="it.command.icon ?? 'command'" [size]="14" class="shrink-0 text-muted" />
            <span class="label">
              @for (part of parts(it); track $index) {
                <span [class.hit]="part.hit">{{ part.text }}</span>
              }
            </span>
            @if (it.command.shortcut) {
              <kbd class="key">{{ it.command.shortcut }}</kbd>
            }
          </div>
        }
      } @empty {
        <p class="px-3 py-3 text-[12.5px] text-faint">No matches.</p>
      }
    </div>
    <div class="flex gap-4 border-t border-line bg-sunken px-3 py-1.5 text-[11px] text-faint">
      <span>↑↓ navigate</span>
      <span>Enter run</span>
      <span class="ml-auto">Esc close</span>
    </div>
  `,
  styles: `
    .item {
      display: flex;
      align-items: center;
      gap: 10px;
      height: 30px;
      margin: 0 4px;
      padding: 0 8px;
      border-radius: 5px;
      cursor: default;
    }
    .item.active {
      background: var(--bg-selected);
    }
    .label {
      min-width: 0;
      flex: 1;
      overflow: hidden;
      text-overflow: ellipsis;
      white-space: nowrap;
    }
    .hit {
      color: var(--accent);
      font-weight: 600;
    }
    .key {
      flex-shrink: 0;
      font: inherit;
      font-size: 11px;
      color: var(--fg-faint);
    }
  `,
})
export class PaletteDialog {
  private readonly ref = inject<DialogRef<void>>(DialogRef)
  private readonly commands = inject(Commands)
  private readonly list = viewChild.required<ElementRef<HTMLDivElement>>('list')

  protected readonly query = signal('')
  protected readonly active = signal(0)

  private readonly items = computed((): Item[] => {
    const term = this.query().trim()
    const groups = new Map<string, Item[]>()
    for (const command of this.commands.list()) {
      const m = fuzzyMatch(term, command.label)
      if (!m) continue
      const item = { command, score: m.score, positions: m.positions }
      groups.set(command.group, [...(groups.get(command.group) ?? []), item])
    }
    const byScore = (a: Item, b: Item) => b.score - a.score || a.command.label.localeCompare(b.command.label)
    // Groups ordered by their best match, so the top hit is first; registration order when nothing is typed.
    return [...groups.values()]
      .map((items) => items.sort(term ? byScore : () => 0))
      .sort((a, b) => (term ? b[0].score - a[0].score : 0))
      .flat()
  })

  /** Items with group headers interleaved; `index` counts selectable items only. */
  protected readonly rows = computed(() => {
    const rows: { key: string; header?: string; item?: Item; index?: number }[] = []
    let group = ''
    this.items().forEach((item, index) => {
      if (item.command.group !== group) {
        group = item.command.group
        rows.push({ key: `h:${group}`, header: group })
      }
      rows.push({ key: item.command.id, item, index })
    })
    return rows
  })

  protected parts(item: Item) {
    return highlight(item.command.label, item.positions)
  }

  protected onKey(e: KeyboardEvent) {
    const count = this.items().length
    if (e.key === 'ArrowDown' || e.key === 'ArrowUp') {
      e.preventDefault()
      if (!count) return
      this.active.update((i) => (i + (e.key === 'ArrowDown' ? 1 : -1) + count) % count)
      queueMicrotask(() =>
        this.list()
          .nativeElement.querySelector(`[data-index="${this.active()}"]`)
          ?.scrollIntoView({ block: 'nearest' }),
      )
    } else if (e.key === 'Enter') {
      e.preventDefault()
      const item = this.items()[this.active()]
      if (item) this.choose(item)
    } else if (e.key.length === 1 || e.key === 'Backspace') {
      // Typing changes the list; start again at the best match.
      queueMicrotask(() => this.active.set(0))
    }
  }

  /** Close first, then act — so focus returns to the app before the action runs. */
  protected choose(item: Item) {
    this.ref.close()
    setTimeout(() => this.commands.execute(item.command.id))
  }
}

@Injectable({ providedIn: 'root' })
export class Palette {
  private readonly dialog = inject(Dialog)
  private readonly overlay = inject(Overlay)

  open() {
    // One at a time: Ctrl+K inside the palette doesn't stack another.
    if (this.dialog.openDialogs.some((d) => d.componentInstance instanceof PaletteDialog)) return
    this.dialog.open(PaletteDialog, {
      positionStrategy: this.overlay.position().global().centerHorizontally().top('12vh'),
      autoFocus: 'input',
      restoreFocus: true,
    })
  }
}
