import {
  ChangeDetectionStrategy,
  Component,
  computed,
  effect,
  ElementRef,
  inject,
  untracked,
  viewChild,
} from '@angular/core'
import { CdkMenu, CdkMenuItem, CdkMenuTrigger } from '@angular/cdk/menu'
import { Commands } from '../core/commands'
import { UiState } from '../core/ui-state'
import { Icon } from '../ui/icon'
import {
  BLUR_RANGE,
  Develop,
  FEATHER,
  Mask,
  MASK_SLIDERS,
  Recipe,
  Section,
  SECTIONS,
  SENSITIVITY,
} from './develop'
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
  imports: [Icon, Slider, HistogramView, LookPicker, CdkMenu, CdkMenuItem, CdkMenuTrigger],
  styles: `
    .mask-row {
      cursor: default;
    }
    .mask-row:hover {
      background: var(--bg-hover);
    }
    .mask-row.on {
      background: color-mix(in srgb, var(--accent) 16%, transparent);
    }
    .seg {
      height: 24px;
      padding: 0 10px;
      border-radius: 12px;
      border: 1px solid var(--border-strong);
      color: var(--fg-muted);
    }
    .seg.on {
      border-color: var(--accent);
      background: color-mix(in srgb, var(--accent) 16%, transparent);
      color: var(--fg);
    }
  `,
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
            @if (s.id === 'effects' && develop.recipe().blur) {
              <y-slider
                [def]="blurRange"
                [value]="develop.recipe().blurRange ?? 15"
                (changed)="develop.setValue(blurRange.key, $event.value, $event.phase)"
              />
              <div class="flex items-center gap-2 px-3 pt-1 text-[12px]">
                <span class="text-muted">Focus</span>
                <span class="flex-1 truncate">{{
                  develop.recipe().focusX === undefined ? 'Automatic (the subject)' : 'A point you picked'
                }}</span>
                @if (develop.recipe().focusX !== undefined) {
                  <button class="btn h-6 px-2" (click)="develop.setFocus(null)">Auto</button>
                }
                <button
                  class="btn h-6 px-2"
                  [class.btn-primary]="develop.pickingFocus()"
                  title="Then click the photo where it should be sharp"
                  (click)="develop.pickingFocus.set(!develop.pickingFocus())"
                >
                  Pick
                </button>
              </div>
              @if (develop.maskBusy(); as busy) {
                <p class="flex items-center gap-2 px-3 py-1 text-[12px] text-muted">
                  <y-icon name="loader" [size]="13" class="animate-spin" />{{ busy }}
                </p>
              }
            }
          </div>
        }
      </section>
    }

    <section #masksSection class="border-t border-line">
      <div class="flex h-8 items-center pr-2 pl-3">
        <button class="flex flex-1 items-center gap-1.5 text-[12.5px] font-medium" (click)="toggle('masks')">
          <y-icon
            [name]="collapsed().has('masks') ? 'chevron-right' : 'chevron-down'"
            [size]="13"
            class="text-faint"
          />
          Masks
          @if (masks().length) {
            <span class="font-normal text-faint tabular-nums">{{ masks().length }}</span>
          }
        </button>
        <button
          class="icon-btn h-6 w-6"
          [title]="commands.tooltip('develop.addGradient')"
          (click)="add('linear')"
        >
          <y-icon name="gradient" [size]="13" />
        </button>
        <button
          class="icon-btn h-6 w-6"
          [title]="commands.tooltip('develop.addRadial')"
          (click)="add('radial')"
        >
          <y-icon name="radial" [size]="13" />
        </button>
        <button
          class="icon-btn h-6 w-6"
          title="AI mask: subject, background or sky"
          [disabled]="!!develop.maskBusy()"
          [cdkMenuTriggerFor]="aiMenu"
        >
          <y-icon name="ai" [size]="13" />
        </button>
        <ng-template #aiMenu>
          <div class="menu" cdkMenu>
            <button class="menu-item" cdkMenuItem (cdkMenuItemTriggered)="develop.addAiMask('subject')">
              Subject
            </button>
            <button class="menu-item" cdkMenuItem (cdkMenuItemTriggered)="develop.addAiMask('background')">
              Background
            </button>
            <button class="menu-item" cdkMenuItem (cdkMenuItemTriggered)="develop.addAiMask('sky')">
              Sky
            </button>
          </div>
        </ng-template>
      </div>
      @if (!collapsed().has('masks')) {
        <div class="pb-2">
          @for (m of masks(); track $index; let i = $index) {
            <div
              class="mask-row mx-2 flex h-7 items-center gap-1.5 rounded px-1.5 text-[12.5px]"
              [class.on]="develop.selectedMask() === i"
              (click)="select(i)"
            >
              <y-icon [name]="maskIcon(m)" [size]="13" class="text-muted" />
              <span class="min-w-0 flex-1 truncate">{{ maskName(m, i) }}</span>
              @if (develop.selectedMask() === i) {
                <button
                  class="icon-btn h-6 w-6"
                  [class.text-fg]="develop.maskTint()"
                  [title]="develop.maskTint() ? 'Hide the mask overlay' : 'Show the mask as a red overlay'"
                  (click)="$event.stopPropagation(); develop.maskTint.set(!develop.maskTint())"
                >
                  <y-icon [name]="develop.maskTint() ? 'eye' : 'eye-off'" [size]="13" />
                </button>
                <button
                  class="icon-btn h-6 w-6"
                  title="Remove this mask"
                  (click)="$event.stopPropagation(); develop.removeMask(i)"
                >
                  <y-icon name="trash" [size]="13" />
                </button>
              } @else if (effect(m)) {
                <span class="truncate text-[11.5px] text-faint">{{ effect(m) }}</span>
              }
            </div>
          } @empty {
            @if (!develop.maskBusy()) {
              <p class="px-3 py-1 text-[12px] leading-relaxed text-faint">
                Adjust part of the photo: a gradient (M) for a sky or foreground, a radial (Shift+M) for a
                face, or let AI find the subject, the background or the sky.
              </p>
            }
          }
          @if (develop.maskBusy(); as busy) {
            <p class="flex items-center gap-2 px-3 py-1 text-[12px] text-muted">
              <y-icon name="loader" [size]="13" class="animate-spin" />{{ busy }}
            </p>
          }

          @if (develop.activeMask(); as m) {
            @let i = develop.selectedMask()!;
            <div class="mt-1.5 flex items-center gap-2 px-3 pb-1 text-[12px]">
              <label class="flex items-center gap-1.5 text-muted">
                <input
                  type="checkbox"
                  class="accent-[var(--accent)]"
                  [checked]="!!m.invert"
                  (change)="
                    develop.updateMask(i, { invert: $any($event.target).checked }, 'set', 'Invert mask')
                  "
                />
                Invert
              </label>
              <span class="flex-1"></span>
              <span class="text-faint">Esc when done</span>
            </div>
            @if (m.kind === 'radial') {
              <y-slider
                [def]="feather"
                [value]="m.feather ?? 50"
                (changed)="develop.updateMask(i, { feather: $event.value }, $event.phase, 'Feather')"
              />
            }
            @for (d of maskSliders; track d.key) {
              <y-slider
                [def]="d"
                [value]="m[d.key] ?? 0"
                (changed)="setMaskValue(i, d, $event.value, $event.phase)"
              />
            }
          }
        </div>
      }
    </section>

    <section #healSection class="border-t border-line">
      <div class="flex h-8 items-center pr-2 pl-3">
        <button class="flex flex-1 items-center gap-1.5 text-[12.5px] font-medium" (click)="toggle('heal')">
          <y-icon
            [name]="collapsed().has('heal') ? 'chevron-right' : 'chevron-down'"
            [size]="13"
            class="text-faint"
          />
          Heal &amp; clone
          @if (develop.spots().length) {
            <span class="font-normal text-faint tabular-nums">{{ develop.spots().length }}</span>
          }
        </button>
        @if (develop.spots().length || develop.proposals() !== null) {
          <button
            class="icon-btn h-6 w-6"
            [class.text-fg]="develop.spotsShown()"
            [title]="develop.spotsShown() ? 'Hide the spot outlines' : 'Show the spot outlines'"
            (click)="develop.spotsShown.set(!develop.spotsShown())"
          >
            <y-icon [name]="develop.spotsShown() ? 'eye' : 'eye-off'" [size]="13" />
          </button>
        }
        <button
          class="icon-btn h-6 w-6"
          [class.text-fg]="develop.healMode()"
          [title]="commands.tooltip('develop.heal')"
          (click)="develop.toggleHeal()"
        >
          <y-icon name="heal" [size]="13" />
        </button>
      </div>
      @if (!collapsed().has('heal')) {
        <div class="pb-2">
          <div class="flex items-center gap-2 px-3 py-1">
            <button
              class="btn h-7 flex-1 justify-center"
              [class.btn-primary]="develop.healMode()"
              [title]="commands.tooltip('develop.heal')"
              (click)="develop.toggleHeal()"
            >
              <y-icon name="heal" [size]="14" />Heal tool
            </button>
            <button
              class="btn h-7 flex-1 justify-center"
              [disabled]="develop.proposals() !== null"
              title="Propose small bright spots on a dark background (floating particles, dust); nothing changes until you add them"
              (click)="develop.findSpecks()"
            >
              <y-icon name="search" [size]="14" />Find specks
            </button>
          </div>
          @if (develop.healMode()) {
            <div class="flex items-center gap-2 px-3 py-1 text-[12px]">
              <span class="text-muted">Brush</span>
              <div class="flex gap-1">
                <button
                  class="seg"
                  [class.on]="develop.brush() === 'heal'"
                  [title]="
                    'Heal: the patch is matched to its new surroundings · ' + commands.tooltip('develop.heal')
                  "
                  (click)="develop.brush.set('heal')"
                >
                  Heal
                </button>
                <button
                  class="seg"
                  [class.on]="develop.brush() === 'clone'"
                  [title]="
                    'Clone: the source copied as it is, for texture and edges · ' +
                    commands.tooltip('develop.clone')
                  "
                  (click)="develop.brush.set('clone')"
                >
                  Clone
                </button>
              </div>
            </div>
          }
          @if (develop.proposals(); as found) {
            <label class="flex items-center gap-2 px-3 py-1 text-[12px] text-muted">
              <input
                type="checkbox"
                [checked]="develop.skipSubject()"
                (change)="develop.setSkipSubject($any($event.target).checked)"
              />
              Skip the subject
              @if (develop.onSubject(); as n) {
                <span class="text-faint tabular-nums">({{ n }} left out)</span>
              }
            </label>
            <y-slider
              [def]="sensitivity"
              [value]="develop.sensitivity()"
              (changed)="develop.setSensitivity($event.value, $event.phase)"
            />
            <div class="flex items-center gap-2 px-3 pt-1 text-[12px]">
              @if (develop.finding()) {
                <span class="flex flex-1 items-center gap-2 text-muted">
                  <y-icon name="loader" [size]="13" class="animate-spin" />Looking…
                </span>
              } @else {
                <span class="flex-1 text-muted tabular-nums">
                  {{ found.length }} {{ found.length === 1 ? 'speck' : 'specks' }} found
                </span>
              }
              <button class="btn h-6 px-2" (click)="develop.discardProposals()">Cancel</button>
              <button
                class="btn btn-primary h-6 px-2"
                [disabled]="!found.length || develop.finding()"
                (click)="develop.acceptProposals()"
              >
                Add
              </button>
            </div>
            <p class="px-3 pt-1 text-[11.5px] leading-relaxed text-faint">
              Shown healed, ringed in yellow. Lower the sensitivity if it rings things that aren't specks.
            </p>
          }
          @if (develop.spots().length) {
            <div class="flex items-center gap-2 px-3 pt-1.5 text-[12px]">
              <span class="flex-1 text-muted tabular-nums">
                {{ develop.spots().length }} {{ develop.spots().length === 1 ? 'spot' : 'spots' }} healed
              </span>
              @if (develop.selectedSpot() !== null) {
                <button class="btn h-6 px-2" (click)="develop.removeSpot(develop.selectedSpot()!)">
                  Remove
                </button>
              }
              <button class="btn h-6 px-2" (click)="develop.clearSpots()">Remove all</button>
            </div>
          }
          @if (develop.healMode()) {
            <p class="px-3 pt-1.5 text-[11.5px] leading-relaxed text-faint">
              Click a speck to heal it, or drag to paint over something longer. Clone copies the source as it
              is (C), for texture and edges. Drag a ring to move it, its dot to resize ([ and ] too), the
              dashed one to copy from elsewhere. Delete removes the picked one; Esc when done.
            </p>
          } @else if (!develop.spots().length && develop.proposals() === null) {
            <p class="px-3 pt-1 text-[12px] leading-relaxed text-faint">
              Remove specks, dust and flare dots: click them with the heal tool (H), paint over bigger things,
              clone texture (C), or let it find the bright specks on a dark background.
            </p>
          }
        </div>
      }
    </section>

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
  protected readonly masks = computed(() => this.develop.recipe().masks ?? [])
  protected readonly maskSliders = MASK_SLIDERS
  protected readonly feather = FEATHER
  protected readonly blurRange = BLUR_RANGE
  protected readonly sensitivity = SENSITIVITY
  private readonly masksSection = viewChild.required<ElementRef<HTMLElement>>('masksSection')
  private readonly healSection = viewChild.required<ElementRef<HTMLElement>>('healSection')

  constructor() {
    // A mask picked (M, Shift+M, or Claude's): open the section and bring its sliders into view.
    effect(() => {
      if (this.develop.selectedMask() === null) return
      untracked(() => {
        if (this.collapsed().has('masks')) this.toggle('masks')
        setTimeout(() =>
          this.masksSection().nativeElement.scrollIntoView({ block: 'nearest', behavior: 'smooth' }),
        )
      })
    })
    effect(() => {
      if (!this.healing()) return
      untracked(() => {
        if (this.collapsed().has('heal')) this.toggle('heal')
        setTimeout(() =>
          this.healSection().nativeElement.scrollIntoView({ block: 'nearest', behavior: 'smooth' }),
        )
      })
    })
  }

  /** The heal tool picked (H) or specks being looked for: open its section and bring it into view. */
  private readonly healing = computed(() => this.develop.healMode() || this.develop.proposals() !== null)

  protected add(kind: 'linear' | 'radial') {
    this.commands.execute(kind === 'linear' ? 'develop.addGradient' : 'develop.addRadial')
  }

  protected setMaskValue(
    i: number,
    d: (typeof MASK_SLIDERS)[number],
    value: number,
    phase: 'start' | 'move' | 'end' | 'set',
  ) {
    this.develop.updateMask(i, { [d.key]: value }, phase, `${d.label} (mask)`)
  }

  protected select(i: number) {
    this.develop.toggleHeal(false)
    this.develop.selectedMask.set(this.develop.selectedMask() === i ? null : i)
  }

  protected maskIcon(m: Mask) {
    return m.kind === 'linear' ? 'gradient' : m.kind === 'radial' ? 'radial' : 'ai'
  }

  protected maskName(m: Mask, i: number) {
    if (m.name) return m.name
    if (m.kind === 'subject') return m.invert ? 'Background' : 'Subject'
    if (m.kind === 'sky') return m.invert ? 'Everything but the sky' : 'Sky'
    const same = this.masks()
      .slice(0, i + 1)
      .filter((x) => x.kind === m.kind).length
    return `${m.kind === 'linear' ? 'Gradient' : 'Radial'} ${same}${m.invert ? ' (inverted)' : ''}`
  }

  /** The sliders a mask moves, briefly ("Exposure −0.6, Temperature +20"). */
  protected effect(m: Mask) {
    const moved = MASK_SLIDERS.filter((d) => m[d.key])
    if (!moved.length) return ''
    const f = (d: (typeof MASK_SLIDERS)[number]) => {
      const v = m[d.key]!
      return `${d.label} ${v > 0 ? '+' : '−'}${Math.abs(v)}`
    }
    return moved.length > 2 ? `${f(moved[0])} +${moved.length - 1}` : moved.map(f).join(', ')
  }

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
