import { CdkMenu, CdkMenuItem, CdkMenuTrigger } from '@angular/cdk/menu'
import { ChangeDetectionStrategy, Component, inject } from '@angular/core'
import { Claude, ClaudeChange } from '../core/claude'
import { Icon } from '../ui/icon'

/**
 * The Claude pill (docs/ui.md §7): up while Claude is using yape over MCP — a dot that pulses while it
 * works, how many changes it made, ↶ to undo the latest. Clicking it lists the changes.
 */
@Component({
  selector: 'y-claude-pill',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [Icon, CdkMenu, CdkMenuItem, CdkMenuTrigger],
  host: { class: 'contents' },
  template: `
    @if (claude.status(); as s) {
      @if (claude.present()) {
        <div class="pill" [class.working]="claude.working()">
          <button
            class="flex h-full items-center gap-2 pr-1.5 pl-2.5"
            [cdkMenuTriggerFor]="list"
            [title]="claude.working() ? 'Claude is working in yape' : 'Claude is connected'"
          >
            <span class="dot"></span>
            <span>Claude</span>
            @if (s.total) {
              <span class="tabular-nums text-muted">{{ s.total }}</span>
            }
          </button>
          @if (s.total) {
            <button class="undo" title="Undo Claude's last change" (click)="claude.undoLast()">
              <y-icon name="undo" [size]="13" />
            </button>
          }
        </div>

        <ng-template #list>
          <div class="menu w-[320px]" cdkMenu>
            @for (c of s.changes; track c.id; let first = $first) {
              <div class="flex items-baseline gap-2 px-2.5 py-1.5 text-[12.5px]" [class.text-muted]="!first">
                <span class="min-w-0 flex-1">{{ c.label }}</span>
                <span class="shrink-0 text-[11px] text-faint tabular-nums">{{ time(c) }}</span>
              </div>
            } @empty {
              <div class="px-2.5 py-1.5 text-[12.5px] text-muted">Claude has only looked so far.</div>
            }
            @if (s.total > s.changes.length) {
              <div class="px-2.5 pb-1 text-[11.5px] text-faint">
                and {{ s.total - s.changes.length }} earlier
              </div>
            }
            @if (s.total) {
              <div class="menu-sep"></div>
              <button class="menu-item" cdkMenuItem (cdkMenuItemTriggered)="claude.undoLast()">
                <y-icon name="undo" [size]="13" />Undo the latest
              </button>
            }
          </div>
        </ng-template>
      }
    }
  `,
  styles: `
    .pill {
      display: flex;
      align-items: center;
      height: 26px;
      border-radius: 13px;
      background: color-mix(in srgb, var(--accent) 14%, transparent);
      color: var(--fg);
      font-size: 12.5px;
    }
    .dot {
      width: 7px;
      height: 7px;
      border-radius: 50%;
      background: var(--accent);
    }
    .working .dot {
      animation: pulse 1s ease-in-out infinite;
    }
    @keyframes pulse {
      50% {
        opacity: 0.25;
        transform: scale(0.7);
      }
    }
    .undo {
      display: flex;
      align-items: center;
      height: 100%;
      padding: 0 9px 0 7px;
      border-left: 1px solid color-mix(in srgb, var(--accent) 30%, transparent);
      border-radius: 0 13px 13px 0;
      color: var(--fg-muted);
    }
    .undo:hover {
      color: var(--fg);
      background: color-mix(in srgb, var(--accent) 14%, transparent);
    }
  `,
})
export class ClaudePill {
  protected readonly claude = inject(Claude)

  protected time(c: ClaudeChange) {
    return new Date(c.at).toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' })
  }
}
