import { Dialog, DIALOG_DATA, DialogRef } from '@angular/cdk/dialog'
import { ChangeDetectionStrategy, Component, inject, Injectable } from '@angular/core'
import { Observable } from 'rxjs'

export interface ConfirmData {
  title: string
  message: string
  /** Rendered right to left in importance; the first is the primary (focused) action. */
  actions: { id: string; label: string }[]
}

/** Small decision dialog; closes with the chosen action id (undefined on Esc). */
@Component({
  selector: 'y-confirm-dialog',
  changeDetection: ChangeDetectionStrategy.OnPush,
  host: { class: 'block w-[420px] max-w-[92vw] rounded-lg border border-line bg-raised p-5 shadow-xl' },
  template: `
    <h2 class="text-[15px] font-medium">{{ data.title }}</h2>
    <p class="mt-2 text-[13px] leading-relaxed text-muted">{{ data.message }}</p>
    <!-- A few actions sit in a row, the main one right; a longer choice list stacks, the first on top. -->
    <div class="mt-5 flex gap-2" [class.flex-row-reverse]="!list" [class.flex-col]="list">
      @for (a of data.actions; track a.id; let first = $first) {
        <button
          class="btn h-[30px] px-3"
          [class.btn-primary]="first"
          [class.justify-center]="list"
          (click)="ref.close(a.id)"
        >
          {{ a.label }}
        </button>
      }
    </div>
  `,
})
export class ConfirmDialog {
  protected readonly ref = inject<DialogRef<string>>(DialogRef)
  protected readonly data = inject<ConfirmData>(DIALOG_DATA)
  /** More than three actions, or long ones: a stacked list fits where a row wouldn't. */
  protected readonly list =
    this.data.actions.length > 3 || this.data.actions.reduce((n, a) => n + a.label.length, 0) > 40
}

@Injectable({ providedIn: 'root' })
export class Confirm {
  private readonly dialog = inject(Dialog)

  ask(data: ConfirmData): Observable<string | undefined> {
    return this.dialog.open<string>(ConfirmDialog, { data, autoFocus: 'first-tabbable', restoreFocus: true })
      .closed
  }
}
