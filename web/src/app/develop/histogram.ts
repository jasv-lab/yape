import { ChangeDetectionStrategy, Component, computed, input } from '@angular/core'
import { Histogram } from './develop'

/**
 * RGB histogram of the current render (from the preview response): the three channels screen-blended
 * (where they overlap it goes white, like Lightroom's) over the luminance in gray. Clipping shows as a
 * bright tick at either end.
 */
@Component({
  selector: 'y-histogram',
  changeDetection: ChangeDetectionStrategy.OnPush,
  host: { class: 'block px-3 pt-3 pb-1' },
  template: `
    <svg
      viewBox="0 0 64 32"
      preserveAspectRatio="none"
      class="h-20 w-full rounded bg-sunken"
      aria-label="Histogram"
    >
      @if (paths(); as p) {
        <path [attr.d]="p.l" fill="var(--fg-faint)" opacity="0.35" />
        <g style="mix-blend-mode: screen">
          <path [attr.d]="p.r" fill="#e5484d" opacity="0.75" />
          <path [attr.d]="p.g" fill="#46a758" opacity="0.75" />
          <path [attr.d]="p.b" fill="#3e63dd" opacity="0.75" />
        </g>
        @if (p.clipLow) {
          <rect x="0" y="0" width="0.6" height="32" fill="#fff" opacity="0.8" />
        }
        @if (p.clipHigh) {
          <rect x="63.4" y="0" width="0.6" height="32" fill="#fff" opacity="0.8" />
        }
      }
    </svg>
  `,
})
export class HistogramView {
  readonly data = input<Histogram | null>(null)

  protected readonly paths = computed(() => {
    const h = this.data()
    if (!h) return null
    const total = h.l.reduce((a, b) => a + b, 0) || 1
    // Scaled to the busiest inner bin, ignoring the end bins (a black border would flatten everything).
    const peak = Math.max(1, ...[h.r, h.g, h.b, h.l].flatMap((c) => c.slice(1, -1)))
    const path = (c: number[]) =>
      'M0,32 ' +
      c
        .map(
          (v, i) =>
            `L${i},${32 - Math.min(32, (v / peak) * 30)} L${i + 1},${32 - Math.min(32, (v / peak) * 30)}`,
        )
        .join(' ') +
      ' L64,32 Z'
    return {
      r: path(h.r),
      g: path(h.g),
      b: path(h.b),
      l: path(h.l),
      clipLow: h.l[0] / total > 0.005,
      clipHigh: (h.r[63] + h.g[63] + h.b[63]) / 3 / total > 0.005,
    }
  })
}
