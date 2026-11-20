import { ChangeDetectionStrategy, Component, computed, inject } from '@angular/core'
import { Commands } from '../core/commands'
import { UiState } from '../core/ui-state'
import { Icon } from '../ui/icon'
import { Develop, Recipe, Section, SECTIONS } from './develop'
import { HistogramView } from './histogram'
import { LookPicker } from './look-picker'
import { Slider } from './slider'

/**
 * The Edit panel of the photo view (docs/ui.md §4): histogram, Auto and Reset, then the sections in the order
 * you'd work — Light, Color, Detail, Effects. Sections collapse (remembered); a section's ↺ shows only when
 * something in it moved.
 */
@Component({
  selector: 'y-edit-panel',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [Icon, Slider, HistogramView, LookPicker],
  host: { class: 'flex w-[300px] shrink-0 flex-col overflow-y-auto border-l border-line bg-bg pb-4' },
  template: `
    <y-histogram [data]="develop.preview()?.histogram ?? null" />
    <div class="flex items-center gap-2 px-3 py-2">
      <button
        class="btn h-7 flex-1 justify-center"
        [title]="commands.tooltip('develop.auto')"
        (click)="develop.auto()"
      >
        <y-icon name="ai" [size]="14" />Auto
      </button>
      <button
        class="btn h-7"
        [title]="commands.tooltip('develop.crop')"
        (click)="commands.execute('develop.crop')"
      >
        <y-icon name="crop" [size]="14" />Crop
      </button>
      <button
        class="btn h-7"
        [disabled]="!develop.edited()"
        [title]="commands.tooltip('develop.reset')"
        (click)="develop.replace({}, 'Reset')"
      >
        <y-icon name="refresh" [size]="14" />Reset
      </button>
    </div>

    <y-look-picker />

    @for (s of sections; track s.id) {
      <section class="border-t border-line">
        <div class="flex h-8 items-center pr-2 pl-3">
          <button class="flex flex-1 items-center gap-1.5 text-[12.5px] font-medium" (click)="toggle(s.id)">
            <y-icon
              [name]="collapsed().has(s.id) ? 'chevron-right' : 'chevron-down'"
              [size]="13"
              class="text-faint"
            />
            {{ s.label }}
          </button>
          @if (touched(s)) {
            <button class="icon-btn h-6 w-6" [title]="'Reset ' + s.label" (click)="resetSection(s)">
              <y-icon name="refresh" [size]="12" />
            </button>
          }
        </div>
        @if (!collapsed().has(s.id)) {
          <div class="pb-2">
            @for (d of s.sliders; track d.key) {
              <y-slider
                [def]="d"
                [value]="develop.recipe()[d.key] ?? 0"
                (changed)="develop.setValue(d.key, $event.value, $event.phase)"
              />
            }
          </div>
        }
      </section>
    }

    <p class="mt-auto px-3 pt-4 text-[11px] leading-relaxed text-faint">
      Hold B for the original · Ctrl+Shift+C / V copy and paste edits · double-click a slider to reset it
    </p>
  `,
})
export class EditPanel {
  protected readonly develop = inject(Develop)
  protected readonly commands = inject(Commands)
  private readonly ui = inject(UiState)

  protected readonly sections = SECTIONS
  protected readonly collapsed = computed(() => new Set(this.ui.state().devCollapsed))

  protected touched(s: Section): boolean {
    const r = this.develop.recipe()
    return s.sliders.some((d) => (r[d.key] ?? 0) !== 0)
  }

  protected resetSection(s: Section) {
    const r: Recipe = { ...this.develop.recipe() }
    for (const d of s.sliders) delete r[d.key]
    this.develop.replace(r, `Reset ${s.label}`)
  }

  protected toggle(id: string) {
    const set = new Set(this.ui.state().devCollapsed)
    if (!set.delete(id)) set.add(id)
    this.ui.update({ devCollapsed: [...set] })
  }
}
