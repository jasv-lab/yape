import { HttpClient } from '@angular/common/http'
import { ChangeDetectionStrategy, Component, computed, inject, signal } from '@angular/core'
import { toObservable, toSignal } from '@angular/core/rxjs-interop'
import { debounceTime, map } from 'rxjs'
import { withToken } from '../core/token'
import { UiState } from '../core/ui-state'
import { Icon } from '../ui/icon'
import { clean, Develop, LOOK_AMOUNT, LookInfo } from './develop'
import { Slider } from './slider'

type Tab = 'All' | 'Color' | 'B&W' | 'Imported'

/**
 * The look picker (docs/ui.md §4, VSCO / Google Photos): live tiles of this photo through each look, with
 * the rest of the edit applied. Hover tries a look on the big photo; a click picks it (one undo step) and
 * shows its Amount. Tabs split color, black-and-white and imported `.cube` looks.
 */
@Component({
  selector: 'y-look-picker',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [Icon, Slider],
  host: { class: 'block border-t border-line' },
  template: `
    <div class="flex h-8 items-center pr-2 pl-3">
      <button class="flex flex-1 items-center gap-1.5 text-[12.5px] font-medium" (click)="toggle()">
        <y-icon [name]="collapsed() ? 'chevron-right' : 'chevron-down'" [size]="13" class="text-faint" />
        Look
        <span class="ml-1 truncate font-normal text-muted">{{ currentName() }}</span>
      </button>
      @if (develop.recipe().look) {
        <button class="icon-btn h-6 w-6" title="No look" (click)="develop.setLook(null)">
          <y-icon name="refresh" [size]="12" />
        </button>
      }
    </div>
    @if (!collapsed()) {
      <div class="flex flex-wrap items-center gap-1 px-3 pb-2">
        @for (t of tabs(); track t) {
          <button class="tab" [class.on]="tab() === t" (click)="tab.set(t)">{{ t }}</button>
        }
        <span class="flex-1"></span>
        <button
          class="text-[11px] text-faint hover:text-fg"
          title="Put .cube LUT files here to use them as looks"
          (click)="openFolder()"
        >
          Add .cube…
        </button>
      </div>
      <div class="grid grid-cols-3 gap-1.5 px-3 pb-2" (mouseleave)="develop.hoverLook.set(undefined)">
        @for (l of shown(); track l.id) {
          <button
            class="tile"
            [class.on]="(develop.recipe().look ?? null) === l.id"
            [title]="l.description ?? l.name"
            (mouseenter)="develop.hoverLook.set(l.id)"
            (click)="develop.setLook(l.id)"
          >
            <img [src]="tileUrl(l.id)" alt="" draggable="false" loading="lazy" />
            <span class="name">{{ l.name }}</span>
          </button>
        }
      </div>
      @if (develop.recipe().look) {
        <y-slider
          [def]="amount"
          [value]="develop.recipe().lookAmount ?? 100"
          (changed)="develop.setValue(amount.key, $event.value, $event.phase)"
        />
      }
    }
  `,
  styles: `
    .tab {
      height: 22px;
      padding: 0 9px;
      border-radius: 11px;
      font-size: 11.5px;
      color: var(--fg-muted);
    }
    .tab:hover {
      background: var(--bg-hover);
    }
    .tab.on {
      background: var(--bg-selected);
      color: var(--fg);
    }
    .tile {
      display: flex;
      flex-direction: column;
      gap: 3px;
      padding: 3px;
      border-radius: 6px;
      text-align: left;
    }
    .tile:hover {
      background: var(--bg-hover);
    }
    .tile.on {
      box-shadow: inset 0 0 0 2px var(--accent);
    }
    .tile img {
      width: 100%;
      aspect-ratio: 3 / 2;
      object-fit: cover;
      border-radius: 4px;
      background: var(--canvas);
    }
    .name {
      overflow: hidden;
      font-size: 11px;
      line-height: 1.2;
      color: var(--fg-muted);
      white-space: nowrap;
      text-overflow: ellipsis;
    }
    .tile.on .name {
      color: var(--fg);
    }
  `,
})
export class LookPicker {
  protected readonly develop = inject(Develop)
  private readonly ui = inject(UiState)
  private readonly http = inject(HttpClient)

  protected readonly amount = LOOK_AMOUNT
  protected readonly tab = signal<Tab>('All')
  protected readonly collapsed = computed(() => this.ui.state().devCollapsed.includes('look'))

  protected readonly tabs = computed((): Tab[] => {
    const looks = this.develop.looks()
    return [
      'All',
      'Color',
      'B&W',
      ...(looks.some((l) => l.group === 'Imported') ? (['Imported'] as Tab[]) : []),
    ]
  })

  protected readonly shown = computed(() => {
    const t = this.tab()
    const none: LookInfo = {
      id: 'none',
      name: 'None',
      group: 'Color',
      description: 'No look: the photo as edited',
    }
    const looks = this.develop.looks().filter((l) => t === 'All' || l.group === t)
    return t === 'All' || t === 'Color' ? [none, ...looks] : looks
  })

  protected readonly currentName = computed(() => {
    const id = this.develop.recipe().look
    return id ? (this.develop.looks().find((l) => l.id === id)?.name ?? id) : ''
  })

  /**
   * The tiles render the edit being made, minus the look — but only once it settles: re-rendering a dozen
   * tiles on every slider step would compete with the big preview. Healed spots are left out too: invisible at
   * tile size, and a couple of thousand of them don't fit in a URL.
   */
  private readonly tileBasis = toSignal(
    toObservable(
      computed(() =>
        JSON.stringify({
          ...clean(this.develop.recipe()),
          look: undefined,
          lookAmount: undefined,
          heal: undefined,
        }),
      ),
    ).pipe(
      debounceTime(400),
      map((json) => encodeURIComponent(json)),
    ),
    { initialValue: encodeURIComponent('{}') },
  )

  constructor() {
    this.develop.loadLooks()
  }

  protected tileUrl(lookId: string): string {
    const id = this.develop.photoId()
    const dpr = Math.min(2, devicePixelRatio)
    return withToken(
      `/img/look/${id}/${encodeURIComponent(lookId === 'none' ? 'none' : lookId)}?s=${Math.round(96 * dpr)}&r=${this.tileBasis()}`,
    )
  }

  protected toggle() {
    const set = new Set(this.ui.state().devCollapsed)
    if (!set.delete('look')) set.add('look')
    this.ui.update({ devCollapsed: [...set] })
  }

  protected openFolder() {
    this.http.post('/api/looks/reveal', {}).subscribe(() => this.develop.loadLooks())
  }
}
