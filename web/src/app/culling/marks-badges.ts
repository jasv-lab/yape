import { ChangeDetectionStrategy, Component, input } from '@angular/core'
import { Photo } from '../library/library'
import { Icon } from '../ui/icon'

export const HINT_TEXT: Record<string, string> = {
  soft: 'Softer than the sharpest frame of its burst',
  clipped: 'Blown highlights',
  dark: 'Crushed shadows',
}

/** A photo's marks and hints as pills, for a header: suggested, hints, label, stars, flag. */
@Component({
  selector: 'y-marks-badges',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [Icon],
  host: { class: 'inline-flex items-center gap-1.5' },
  template: `
    @let p = photo();
    @if (p.burst?.best && p.burst!.size > 1) {
      <span class="pill pill-accent" title="The sharpest frame of its burst without blown highlights">
        suggested
      </span>
    }
    @for (h of p.hints; track h) {
      <span class="pill pill-warn" [title]="hints[h]">{{ h }}</span>
    }
    @if (p.label) {
      <span class="pill pill-tonal" [title]="p.label + ' label'">
        <span class="dot" [attr.data-label]="p.label"></span>{{ p.label }}
      </span>
    }
    <span class="pill pill-tonal stars" [title]="p.rating ? p.rating + ' stars' : 'No stars'">
      @for (n of [1, 2, 3, 4, 5]; track n) {
        <span [class.on]="n <= p.rating">★</span>
      }
    </span>
    @if (p.flag > 0) {
      <span class="pill pill-pick"><y-icon name="flag" [size]="12" />Pick</span>
    } @else if (p.flag < 0) {
      <span class="pill pill-reject"><y-icon name="x" [size]="12" />Rejected</span>
    }
  `,
  styles: `
    .stars {
      gap: 1px;
      color: var(--fg-faint);
    }
    .stars .on {
      color: var(--star);
    }
    .dot {
      width: 8px;
      height: 8px;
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
  protected readonly hints = HINT_TEXT
}
