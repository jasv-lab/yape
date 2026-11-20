import { DIALOG_DATA, DialogRef } from '@angular/cdk/dialog'
import { HttpClient, HttpErrorResponse } from '@angular/common/http'
import { ChangeDetectionStrategy, Component, inject, signal } from '@angular/core'
import { catchError, of } from 'rxjs'
import { ExportSettings, UiState } from '../core/ui-state'
import { errorText } from '../library/library'
import { Icon } from '../ui/icon'

export interface ExportData {
  ids: number[]
}

const SIZES = [
  { value: 0, label: 'Full size' },
  { value: 3840, label: '3840 px (4K screen)' },
  { value: 2560, label: '2560 px' },
  { value: 2048, label: '2048 px (web, social)' },
  { value: 1080, label: '1080 px' },
]

/**
 * Export (docs/ui.md §6, Recraft-like): format, quality, size, metadata, folder — the last choices
 * remembered, so the next export is one Enter. The work runs in the background; progress is in the status bar.
 */
@Component({
  selector: 'y-export-dialog',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [Icon],
  host: { class: 'block w-[440px] max-w-[92vw] rounded-lg border border-line bg-raised p-5 shadow-xl' },
  template: `
    <h2 class="text-[15px] font-medium">
      Export {{ data.ids.length }} photo{{ data.ids.length > 1 ? 's' : '' }}
    </h2>

    <div class="mt-4 grid grid-cols-[110px_1fr] items-center gap-x-3 gap-y-3 text-[12.5px]">
      <span class="text-muted">Format</span>
      <div class="flex gap-1">
        <button class="seg" [class.on]="s().format === 'jpeg'" (click)="patch({ format: 'jpeg' })">
          JPEG
        </button>
        <button class="seg" [class.on]="s().format === 'tiff'" (click)="patch({ format: 'tiff' })">
          TIFF 16-bit
        </button>
      </div>

      @if (s().format === 'jpeg') {
        <span class="text-muted">Quality</span>
        <div class="flex items-center gap-2">
          <input
            type="range"
            min="50"
            max="100"
            step="1"
            class="flex-1 accent-[var(--accent)]"
            [value]="s().quality"
            (input)="patch({ quality: $any($event.target).valueAsNumber })"
          />
          <span class="w-8 text-right tabular-nums">{{ s().quality }}</span>
        </div>
      }

      <span class="text-muted">Size</span>
      <select
        class="h-7 rounded border border-line-strong bg-sunken px-2"
        [value]="s().longEdge"
        (change)="patch({ longEdge: +$any($event.target).value })"
      >
        @for (o of sizes; track o.value) {
          <option [value]="o.value">{{ o.label }}</option>
        }
      </select>

      <span class="text-muted">Metadata</span>
      <div class="flex flex-col gap-1">
        <label class="flex items-center gap-2">
          <input
            type="checkbox"
            [checked]="s().metadata"
            (change)="patch({ metadata: $any($event.target).checked })"
          />
          Keep capture details (EXIF)
        </label>
        <label class="flex items-center gap-2" [class.opacity-50]="!s().metadata">
          <input
            type="checkbox"
            [disabled]="!s().metadata"
            [checked]="s().gps"
            (change)="patch({ gps: $any($event.target).checked })"
          />
          Include location (GPS)
        </label>
      </div>

      <span class="text-muted">Folder</span>
      <div class="flex min-w-0 items-center gap-2">
        <span class="min-w-0 flex-1 truncate" [title]="folder()">{{ folder() }}</span>
        <button class="btn h-7" (click)="pick()"><y-icon name="folder" [size]="13" />Change…</button>
      </div>
    </div>

    @if (error()) {
      <p class="mt-3 text-[12px] text-danger">{{ error() }}</p>
    }

    <div class="mt-5 flex flex-row-reverse gap-2">
      <button class="btn btn-primary h-[30px] px-4" (click)="go()">Export</button>
      <button class="btn h-[30px] px-3" (click)="ref.close()">Cancel</button>
    </div>
  `,
  styles: `
    .seg {
      height: 26px;
      padding: 0 10px;
      border-radius: 13px;
      border: 1px solid var(--border-strong);
      color: var(--fg-muted);
    }
    .seg.on {
      border-color: var(--accent);
      background: color-mix(in srgb, var(--accent) 16%, transparent);
      color: var(--fg);
    }
  `,
})
export class ExportDialog {
  protected readonly ref = inject<DialogRef<boolean>>(DialogRef)
  protected readonly data = inject<ExportData>(DIALOG_DATA)
  private readonly http = inject(HttpClient)
  private readonly ui = inject(UiState)

  protected readonly sizes = SIZES
  protected readonly s = signal<ExportSettings>(this.ui.state().export)
  protected readonly folder = signal('')
  protected readonly error = signal('')

  constructor() {
    this.http.get<{ folder: string }>('/api/export/settings').subscribe((r) => this.folder.set(r.folder))
  }

  protected patch(p: Partial<ExportSettings>) {
    this.s.update((s) => ({ ...s, ...p }))
  }

  protected pick() {
    this.http
      .post<{ folder: string } | null>('/api/export/pick-folder', {})
      .pipe(
        catchError((e: HttpErrorResponse) => {
          // Headless (no window): ask for a path instead.
          const path = e.status === 409 ? prompt('Export folder:', this.folder()) : null
          return of(path ? { folder: path } : null)
        }),
      )
      .subscribe((r) => r?.folder && this.folder.set(r.folder))
  }

  protected go() {
    const s = this.s()
    this.ui.update({ export: s })
    this.http.post('/api/export', { ids: this.data.ids, folder: this.folder(), ...s }).subscribe({
      next: () => this.ref.close(true),
      error: (e) => this.error.set(errorText(e)),
    })
  }
}
