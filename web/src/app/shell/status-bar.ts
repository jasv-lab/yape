import { ChangeDetectionStrategy, Component, computed, inject, input } from '@angular/core'
import { AiModels } from '../core/ai-models'
import { UiState } from '../core/ui-state'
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
      @if (library.shown().length !== library.visible().length) {
        <span>{{ library.shown().length.toLocaleString() }} shown</span>
      }
      @if (selected() > 1) {
        <span>{{ selected().toLocaleString() }} selected</span>
      }
      @if (counts().picked) {
        <span>{{ counts().picked }} picked</span>
      }
      @if (counts().rejected) {
        <span>{{ counts().rejected }} rejected</span>
      }
    } @else {
      <span>No photos yet</span>
    }
    <span class="ml-auto"></span>
    @if (scan(); as s) {
      <span>Scanning {{ s.name }} · {{ s.done.toLocaleString() }} / {{ s.total.toLocaleString() }}</span>
    }
    @if (library.analysis(); as a) {
      <span>Analyzing {{ a.done.toLocaleString() }} / {{ a.total.toLocaleString() }}</span>
    }
    @if (stitching(); as s) {
      <span>{{ s.label }} {{ s.count }} photos…</span>
    }
    @if (exporting(); as x) {
      <span>Exporting {{ x.done }} / {{ x.total }}</span>
    }
    @if (aiModels.downloading(); as d) {
      <span>Downloading {{ d.name }} · {{ ((d.done / d.total) * 100).toFixed(0) }}%</span>
    }
    @if (library.thumbs(); as t) {
      <span>Thumbnails {{ t.done.toLocaleString() }} / {{ t.total.toLocaleString() }}</span>
    }
    <button
      class="hover:text-fg"
      [class.text-faint]="!ui.state().autoAdvance"
      [title]="
        'After a flag or rating, go to the next photo · click to turn ' +
        (ui.state().autoAdvance ? 'off' : 'on')
      "
      (click)="ui.update({ autoAdvance: !ui.state().autoAdvance })"
    >
      Auto-advance {{ ui.state().autoAdvance ? 'on' : 'off' }}
    </button>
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
  protected readonly ui = inject(UiState)
  protected readonly aiModels = inject(AiModels)

  readonly selected = input(0)
  readonly exporting = input<{ done: number; total: number } | null>(null)
  readonly stitching = input<{ label: string; count: number } | null>(null)

  protected readonly counts = computed(() => {
    let picked = 0
    let rejected = 0
    for (const p of this.library.visible()) {
      if (p.flag > 0) picked++
      else if (p.flag < 0) rejected++
    }
    return { picked, rejected }
  })

  protected readonly scan = computed(() => {
    const f = this.library.scanning()[0]
    return f?.scan ? { name: f.name, ...f.scan } : null
  })

  protected restart() {
    this.updates.restart().subscribe()
  }
}
