import { ChangeDetectionStrategy, Component, computed, input, output, signal } from '@angular/core'
import { SliderDef } from './develop'

/**
 * One edit slider (docs/ui.md §4, Visual Electric / Telegram): label left, value right — accent-colored
 * once it's moved — and the track below. Bipolar sliders fill from the center; temperature, tint and
 * saturation show their colors on the track. Double-click resets; click the value to type one.
 */
@Component({
  selector: 'y-slider',
  changeDetection: ChangeDetectionStrategy.OnPush,
  host: { class: 'block px-3 py-1' },
  template: `
    <div class="flex h-5 items-center text-[12px]" (dblclick)="reset()">
      <span class="flex-1 text-muted" [title]="'Double-click to reset'">{{ def().label }}</span>
      @if (typing()) {
        <input
          #box
          class="val w-14 rounded border border-line-strong bg-sunken px-1 text-right outline-none"
          [value]="value()"
          (keydown.enter)="typed(box.value)"
          (keydown.escape)="typing.set(false)"
          (blur)="typed(box.value)"
          autofocus
        />
      } @else {
        <button
          class="val"
          [class.on]="value() !== (def().neutral ?? 0)"
          (click)="typing.set(true)"
          title="Click to type a value"
        >
          {{ display() }}
        </button>
      }
    </div>
    <input
      type="range"
      class="track"
      [class.colored]="!!def().track"
      [style.--track]="def().track ?? null"
      [style.--fill]="fill()"
      [min]="def().min"
      [max]="def().max"
      [step]="def().step"
      [value]="value()"
      [attr.aria-label]="def().label"
      (pointerdown)="changed.emit({ value: value(), phase: 'start' })"
      (input)="changed.emit({ value: $any($event.target).valueAsNumber, phase: 'move' })"
      (change)="changed.emit({ value: $any($event.target).valueAsNumber, phase: 'end' })"
      (dblclick)="reset()"
    />
  `,
  styles: `
    .val {
      font-variant-numeric: tabular-nums;
      color: var(--fg-faint);
      text-align: right;
      min-width: 3.5em;
    }
    .val.on {
      color: var(--accent);
    }
    .track {
      -webkit-appearance: none;
      appearance: none;
      width: 100%;
      height: 14px;
      background: transparent;
      cursor: pointer;
    }
    .track::-webkit-slider-runnable-track {
      height: 3px;
      border-radius: 2px;
      background: var(--fill);
    }
    .track.colored::-webkit-slider-runnable-track {
      background: var(--track);
      opacity: 0.85;
    }
    .track::-webkit-slider-thumb {
      -webkit-appearance: none;
      width: 12px;
      height: 12px;
      margin-top: -4.5px;
      border-radius: 50%;
      background: var(--fg);
      box-shadow: 0 0 0 2px var(--bg);
    }
    .track:focus-visible {
      outline: none;
    }
    .track:focus-visible::-webkit-slider-thumb {
      box-shadow:
        0 0 0 2px var(--bg),
        0 0 0 4px var(--accent);
    }
  `,
})
export class Slider {
  readonly def = input.required<SliderDef>()
  readonly value = input(0)
  readonly changed = output<{ value: number; phase: 'start' | 'move' | 'end' | 'set' }>()

  protected readonly typing = signal(false)

  protected readonly display = computed(() => {
    const v = this.value()
    const d = this.def()
    const text = d.step < 1 ? v.toFixed(2) : Math.round(v).toString()
    return v > 0 && d.min < 0 ? `+${text}` : text
  })

  /** The filled part: from the center for bipolar sliders, from the left otherwise. */
  protected readonly fill = computed(() => {
    const { min, max } = this.def()
    const pos = ((this.value() - min) / (max - min)) * 100
    const zero = ((Math.max(min, Math.min(0, max)) - min) / (max - min)) * 100
    const [a, b] = pos < zero ? [pos, zero] : [zero, pos]
    const line = 'var(--border-strong)'
    return `linear-gradient(90deg, ${line} ${a}%, var(--accent) ${a}%, var(--accent) ${b}%, ${line} ${b}%)`
  })

  protected reset() {
    const neutral = this.def().neutral ?? 0
    if (this.value() !== neutral) this.changed.emit({ value: neutral, phase: 'set' })
  }

  protected typed(text: string) {
    this.typing.set(false)
    const v = Number(text.replace(',', '.').replace('+', ''))
    if (!Number.isFinite(v)) return
    const { min, max } = this.def()
    const clamped = Math.max(min, Math.min(max, v))
    if (clamped !== this.value()) this.changed.emit({ value: clamped, phase: 'set' })
  }
}
