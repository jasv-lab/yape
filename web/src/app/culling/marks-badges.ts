import { ChangeDetectionStrategy, Component, input } from '@angular/core'
import { Photo } from '../library/library'
import { Icon } from '../ui/icon'

const HINTS: Record<string, string> = {
  soft: 'Softer than the sharpest frame of its burst',
  clipped: 'Blown highlights',
  dark: 'Crushed shadows',
}

/** A photo's marks and hints in one line: flag, stars, label, hints, "suggested" for a burst's pick. */
@Component({
  selector: 'y-marks-badges',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [Icon],
  host: { class: 'inline-flex items-center gap-2 text-[12px]' },
  template: `
    @let p = photo();
    @if (p.burst?.best && p.burst!.size > 1) {
      <span class="text-accent" title="The sharpest frame of its burst without blown highlights"
        >suggested</span
      >
    }
    @for (h of p.hints; track h) {
      <span class="text-warning" [title]="hints[h]">{{ h }}</span>
    }
    @if (p.label) {
      <span class="dot" [attr.data-label]="p.label" [title]="p.label + ' label'"></span>
    }
    <span class="stars" [title]="p.rating + ' stars'">
      @for (n of [1, 2, 3, 4, 5]; track n) {
        <span [class.on]="n <= p.rating">★</span>
      }
    </span>
    @if (p.flag > 0) {
      <span class="inline-flex items-center gap-1 text-fg"><y-icon name="flag" [size]="13" />Pick</span>
    } @else if (p.flag < 0) {
      <span class="inline-flex items-center gap-1 text-reject"><y-icon name="x" [size]="13" />Rejected</span>
    }
  `,
  styles: `
    .stars {
      letter-spacing: 1px;
      color: var(--border-strong);
    }
    .stars .on {
      color: var(--star);
    }
    .dot {
      width: 10px;
      height: 10px;
      border-radius: 50%;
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
  `,
})
export class MarksBadges {
  readonly photo = input.required<Photo>()
  protected readonly hints = HINTS
}
