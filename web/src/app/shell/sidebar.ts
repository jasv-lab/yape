import { ChangeDetectionStrategy, Component, signal } from '@angular/core'
import { Icon, IconName } from '../ui/icon'

interface Section {
  id: string
  label: string
  icon: IconName
  empty: string
}

/**
 * Folders, Collections, Smart filters (docs/ui.md §2). Narrow, collapsible sections; Ctrl+B hides it all.
 * Empty until the Library module lands.
 */
@Component({
  selector: 'y-sidebar',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [Icon],
  host: { class: 'flex w-56 shrink-0 flex-col overflow-y-auto border-r border-line bg-bg py-2' },
  template: `
    @for (s of sections; track s.id) {
      <section class="mb-1">
        <button
          class="flex h-7 w-full items-center gap-1.5 px-3 text-[11.5px] font-medium tracking-wide text-muted uppercase hover:text-fg"
          (click)="toggle(s.id)"
          [attr.aria-expanded]="!collapsed().has(s.id)"
        >
          <y-icon [name]="collapsed().has(s.id) ? 'chevron-right' : 'chevron-down'" [size]="12" />
          {{ s.label }}
        </button>
        @if (!collapsed().has(s.id)) {
          <p class="px-3 pt-0.5 pb-2 pl-[30px] text-[12px] leading-snug text-faint">{{ s.empty }}</p>
        }
      </section>
    }
  `,
})
export class Sidebar {
  protected readonly sections: Section[] = [
    { id: 'folders', label: 'Folders', icon: 'folder', empty: 'Folders you add appear here.' },
    { id: 'collections', label: 'Collections', icon: 'collection', empty: 'No collections yet.' },
    { id: 'smart', label: 'Smart filters', icon: 'smart', empty: 'Save a filter from the chip bar.' },
  ]

  protected readonly collapsed = signal(new Set<string>())

  protected toggle(id: string) {
    this.collapsed.update((set) => {
      const next = new Set(set)
      if (!next.delete(id)) next.add(id)
      return next
    })
  }
}
