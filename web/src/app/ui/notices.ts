import { ChangeDetectionStrategy, Component, inject, Injectable, signal } from '@angular/core'
import { Icon } from './icon'

export interface Notice {
  id: number
  text: string
  kind: 'info' | 'error'
  action?: { label: string; run: () => void }
}

/** Short, non-modal messages in the bottom-right corner (docs/ui.md §1: never block). */
@Injectable({ providedIn: 'root' })
export class Notices {
  private next = 1
  readonly list = signal<Notice[]>([])

  show(text: string, kind: Notice['kind'] = 'info', action?: Notice['action']) {
    const id = this.next++
    this.list.update((l) => [...l.slice(-2), { id, text, kind, action }])
    setTimeout(() => this.dismiss(id), kind === 'error' || action ? 8000 : 4000)
  }

  dismiss(id: number) {
    this.list.update((l) => l.filter((n) => n.id !== id))
  }
}

@Component({
  selector: 'y-notices',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [Icon],
  host: { class: 'pointer-events-none fixed right-4 bottom-9 z-50 flex w-[360px] flex-col gap-2' },
  template: `
    @for (n of notices.list(); track n.id) {
      <div
        class="pointer-events-auto flex items-start gap-2 rounded-md border border-line-strong bg-raised px-3 py-2 text-[12.5px] shadow-lg"
        [class.text-danger]="n.kind === 'error'"
        role="status"
      >
        <span class="flex-1 leading-snug">{{ n.text }}</span>
        @if (n.action; as a) {
          <button class="shrink-0 text-accent hover:underline" (click)="a.run(); notices.dismiss(n.id)">
            {{ a.label }}
          </button>
        }
        <button class="icon-btn -mr-1 h-5 w-5" (click)="notices.dismiss(n.id)" aria-label="Dismiss">
          <y-icon name="x" [size]="12" />
        </button>
      </div>
    }
  `,
})
export class NoticesHost {
  protected readonly notices = inject(Notices)
}
