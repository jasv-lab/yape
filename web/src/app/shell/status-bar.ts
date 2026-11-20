import { ChangeDetectionStrategy, Component, computed, inject, input } from '@angular/core'
import { Updates } from '../core/updates'
import { Library } from '../library/library'

/**
 * 24px status line (docs/ui.md §2): counts on the left, background work and updates on the right.
 * Nothing here is ever modal.
 */
@Component({
  selector: 'y-status-bar',
  changeDetection: ChangeDetectionStrategy.OnPush,
  host: {
    class:
      'flex h-6 shrink-0 items-center gap-4 border-t border-line bg-sunken px-3 text-[11.5px] text-muted',
  },
  template: `
    @if (library.folders().length) {
      <span>{{ library.visible().length.toLocaleString() }} photos</span>
      @if (selected() > 1) {
        <span>{{ selected().toLocaleString() }} selected</span>
      }
    } @else {
      <span>No photos yet</span>
    }
    <span class="ml-auto"></span>
    @if (scan(); as s) {
      <span>Scanning {{ s.name }} · {{ s.done.toLocaleString() }} / {{ s.total.toLocaleString() }}</span>
    }
    @if (library.thumbs(); as t) {
      <span>Thumbnails {{ t.done.toLocaleString() }} / {{ t.total.toLocaleString() }}</span>
    }
    @if (updates.status(); as s) {
      @if (s.state === 'downloading') {
        <span>Downloading {{ s.available }} · {{ s.progress }}%</span>
      } @else if (s.state === 'ready') {
        <button class="text-accent hover:underline" (click)="restart()">
          Restart to update to {{ s.available }}
        </button>
      } @else if (s.current) {
        <span class="text-faint">yape {{ s.current }}</span>
      }
    }
  `,
})
export class StatusBar {
  protected readonly updates = inject(Updates)
  protected readonly library = inject(Library)

  readonly selected = input(0)

  protected readonly scan = computed(() => {
    const f = this.library.scanning()[0]
    return f?.scan ? { name: f.name, ...f.scan } : null
  })

  protected restart() {
    this.updates.restart().subscribe()
  }
}
