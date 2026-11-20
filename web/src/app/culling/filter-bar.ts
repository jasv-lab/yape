import { CdkMenu, CdkMenuItem, CdkMenuItemRadio, CdkMenuTrigger } from '@angular/cdk/menu'
import { ChangeDetectionStrategy, Component, computed, inject } from '@angular/core'
import { Filters, NO_FILTERS } from '../core/ui-state'
import { Library } from '../library/library'
import { Icon } from '../ui/icon'

const FLAGS: { value: Filters['flag']; label: string }[] = [
  { value: 'all', label: 'Any flag' },
  { value: 'notRejected', label: 'Not rejected' },
  { value: 'picked', label: 'Picked' },
  { value: 'unflagged', label: 'Unflagged' },
  { value: 'rejected', label: 'Rejected' },
]
const LABELS = ['Red', 'Yellow', 'Green', 'Blue', 'Purple']
const HINTS: { value: Filters['hint']; label: string }[] = [
  { value: 'soft', label: 'Soft (in its burst)' },
  { value: 'clipped', label: 'Blown highlights' },
  { value: 'dark', label: 'Crushed shadows' },
]

/**
 * The chip filter bar (docs/ui.md §2, Air's pattern): one chip per kind of filter, each a small menu; an
 * active chip shows its value and an ×. Saving a combination as a smart filter comes with Organizing.
 */
@Component({
  selector: 'y-filter-bar',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [Icon, CdkMenu, CdkMenuItem, CdkMenuItemRadio, CdkMenuTrigger],
  host: { class: 'flex items-center gap-1.5' },
  template: `
    @let f = library.filters();
    <button class="chip" [class.on]="f.flag !== 'all'" [cdkMenuTriggerFor]="flagMenu">
      <y-icon name="flag" [size]="12" />{{ flagText() }}
      @if (f.flag !== 'all') {
        <span class="x" (click)="clear($event, { flag: 'all' })" aria-label="Clear">×</span>
      }
    </button>
    <button class="chip" [class.on]="f.minRating > 0" [cdkMenuTriggerFor]="starMenu">
      <y-icon name="star" [size]="12" />{{ f.minRating ? '≥ ' + '★'.repeat(f.minRating) : 'Stars' }}
      @if (f.minRating) {
        <span class="x" (click)="clear($event, { minRating: 0 })" aria-label="Clear">×</span>
      }
    </button>
    <button class="chip" [class.on]="!!f.label" [cdkMenuTriggerFor]="labelMenu">
      @if (f.label) {
        <span class="dot" [attr.data-label]="f.label"></span>{{ f.label }}
        <span class="x" (click)="clear($event, { label: null })" aria-label="Clear">×</span>
      } @else {
        <span class="dot"></span>Label
      }
    </button>
    <button class="chip" [class.on]="!!f.hint" [cdkMenuTriggerFor]="hintMenu">
      {{ hintText() }}
      @if (f.hint) {
        <span class="x" (click)="clear($event, { hint: null })" aria-label="Clear">×</span>
      }
    </button>
    @if (active()) {
      <button class="ml-1 text-[11.5px] text-muted hover:text-fg" (click)="library.setFilters(none)">
        Clear all
      </button>
    }

    <ng-template #flagMenu>
      <div class="menu" cdkMenu>
        @for (o of flags; track o.value) {
          <button
            class="menu-item"
            cdkMenuItemRadio
            [cdkMenuItemChecked]="f.flag === o.value"
            (cdkMenuItemTriggered)="library.setFilters({ flag: o.value })"
          >
            {{ o.label }}
          </button>
        }
      </div>
    </ng-template>
    <ng-template #starMenu>
      <div class="menu" cdkMenu>
        @for (n of [0, 1, 2, 3, 4, 5]; track n) {
          <button
            class="menu-item"
            cdkMenuItemRadio
            [cdkMenuItemChecked]="f.minRating === n"
            (cdkMenuItemTriggered)="library.setFilters({ minRating: n })"
          >
            {{ n ? '≥ ' + '★'.repeat(n) : 'Any rating' }}
          </button>
        }
      </div>
    </ng-template>
    <ng-template #labelMenu>
      <div class="menu" cdkMenu>
        <button class="menu-item" cdkMenuItem (cdkMenuItemTriggered)="library.setFilters({ label: null })">
          Any label
        </button>
        @for (l of labels; track l) {
          <button
            class="menu-item"
            cdkMenuItemRadio
            [cdkMenuItemChecked]="f.label === l"
            (cdkMenuItemTriggered)="library.setFilters({ label: l })"
          >
            <span class="dot" [attr.data-label]="l"></span>{{ l }}
          </button>
        }
      </div>
    </ng-template>
    <ng-template #hintMenu>
      <div class="menu" cdkMenu>
        <button class="menu-item" cdkMenuItem (cdkMenuItemTriggered)="library.setFilters({ hint: null })">
          Any
        </button>
        @for (h of hints; track h.value) {
          <button
            class="menu-item"
            cdkMenuItemRadio
            [cdkMenuItemChecked]="f.hint === h.value"
            (cdkMenuItemTriggered)="library.setFilters({ hint: h.value })"
          >
            {{ h.label }}
          </button>
        }
      </div>
    </ng-template>
  `,
  styles: `
    .chip {
      display: inline-flex;
      align-items: center;
      gap: 5px;
      height: 24px;
      padding: 0 9px;
      border-radius: 12px;
      border: 1px solid var(--border-strong);
      color: var(--fg-muted);
      font-size: 12px;
    }
    .chip:hover {
      color: var(--fg);
      background: var(--bg-hover);
    }
    .chip.on {
      border-color: var(--accent);
      color: var(--fg);
      background: color-mix(in srgb, var(--accent) 14%, transparent);
    }
    .x {
      margin-right: -3px;
      padding: 0 2px;
      color: var(--fg-muted);
    }
    .x:hover {
      color: var(--fg);
    }
    .dot {
      display: inline-block;
      width: 9px;
      height: 9px;
      border-radius: 50%;
      border: 1px solid var(--border-strong);
    }
    .dot[data-label='Red'] {
      background: #e5484d;
    }
    .dot[data-label='Yellow'] {
      background: #f5d90a;
    }
    .dot[data-label='Green'] {
      background: #46a758;
    }
    .dot[data-label='Blue'] {
      background: #3e63dd;
    }
    .dot[data-label='Purple'] {
      background: #8e4ec6;
    }
    .menu-item[aria-checked='true'] {
      color: var(--accent);
    }
  `,
})
export class FilterBar {
  protected readonly library = inject(Library)
  protected readonly flags = FLAGS
  protected readonly labels = LABELS
  protected readonly hints = HINTS
  protected readonly none = NO_FILTERS

  protected readonly active = this.library.filtering
  protected readonly flagText = computed(() => {
    const f = this.library.filters().flag
    return f === 'all' ? 'Flag' : FLAGS.find((o) => o.value === f)!.label
  })
  protected readonly hintText = computed(() => {
    const h = this.library.filters().hint
    return h ? HINTS.find((o) => o.value === h)!.label : 'Hints'
  })

  protected clear(e: Event, patch: Partial<Filters>) {
    e.stopPropagation()
    this.library.setFilters(patch)
  }
}
