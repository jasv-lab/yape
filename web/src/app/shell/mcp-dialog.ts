import { DialogRef } from '@angular/cdk/dialog'
import { HttpClient } from '@angular/common/http'
import { ChangeDetectionStrategy, Component, computed, inject, signal } from '@angular/core'
import { Icon } from '../ui/icon'

interface McpStatus {
  enabled: boolean
  listening: boolean
  port: number
  url: string
  token: string
  command: string
}

/** Switch the MCP server on/off and get the one-line `claude mcp add` command (as in yadbc). */
@Component({
  selector: 'y-mcp-dialog',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [Icon],
  host: { class: 'block w-[560px] max-w-[92vw] rounded-lg border border-line bg-raised p-5 shadow-xl' },
  template: `
    <div class="flex items-center gap-3">
      <h2 class="flex-1 text-[15px] font-medium">MCP server for Claude</h2>
      @if (status(); as s) {
        <label class="flex items-center gap-2 text-[13px]">
          <input
            type="checkbox"
            class="accent-[var(--accent)]"
            [checked]="s.enabled"
            (change)="setEnabled($any($event.target).checked)"
          />
          {{ s.enabled ? 'On' : 'Off' }}
        </label>
      }
    </div>
    <p class="mt-2 text-[12.5px] text-muted">
      Lets Claude Code (or any MCP client) browse your library, compare bursts on contact sheets, pick, rate
      and label, and edit with looks — while yape is running. Edits are recipes like yours; originals are
      never written. Everything Claude changes shows in the top bar, where you can undo it.
    </p>

    @if (status(); as s) {
      @if (!s.listening) {
        <p class="mt-3 rounded bg-sunken px-3 py-2 text-[12.5px] text-muted">
          Port {{ s.port }} was taken when yape started (another yape window?), so MCP isn't available in this
          one.
        </p>
      }

      <div class="mt-4 text-[12px] text-muted">Add it to Claude Code (once — the token is kept):</div>
      <div class="mt-1 flex items-start gap-2 rounded border border-line bg-sunken p-2">
        <code class="min-w-0 flex-1 font-mono text-[11.5px] break-all select-text">{{
          revealed() ? s.command : masked()
        }}</code>
        <button
          class="icon-btn"
          [title]="revealed() ? 'Hide token' : 'Show token'"
          (click)="revealed.set(!revealed())"
        >
          <y-icon [name]="revealed() ? 'lock' : 'unlock'" [size]="13" />
        </button>
        <button class="icon-btn" title="Copy command" (click)="copy(s.command)">
          <y-icon [name]="copied() ? 'check' : 'copy'" [size]="13" />
        </button>
      </div>

      <p class="mt-4 text-[11.5px] text-faint">
        File names, EXIF fields and the pictures themselves can carry text written by anyone. The tools tell
        Claude to treat them as data; exports only go to your export folder and nothing is ever deleted.
      </p>

      <div class="mt-5 flex items-center gap-2">
        <button
          class="btn h-[30px] px-3"
          (click)="regenerate()"
          title="Clients using the old token stop working"
        >
          New token
        </button>
        <span class="flex-1"></span>
        <button class="btn btn-primary h-[30px] px-4" (click)="ref.close()">Done</button>
      </div>
    } @else {
      <p class="mt-4 text-[12px] text-faint">Loading…</p>
    }
  `,
})
export class McpDialog {
  protected readonly ref = inject<DialogRef<void>>(DialogRef)
  private readonly http = inject(HttpClient)

  protected readonly status = signal<McpStatus | null>(null)
  protected readonly revealed = signal(false)
  protected readonly copied = signal(false)
  protected readonly masked = computed(() => {
    const s = this.status()
    return s ? s.command.replace(s.token, s.token.slice(0, 10) + '…') : ''
  })

  constructor() {
    this.http.get<McpStatus>('/api/mcp').subscribe((s) => this.status.set(s))
  }

  protected setEnabled(enabled: boolean) {
    this.http.put<McpStatus>('/api/mcp', { enabled }).subscribe((s) => this.status.set(s))
  }

  protected regenerate() {
    this.http.post<McpStatus>('/api/mcp/token', {}).subscribe((s) => this.status.set(s))
  }

  protected copy(text: string) {
    navigator.clipboard.writeText(text)
    this.copied.set(true)
    setTimeout(() => this.copied.set(false), 1200)
  }
}
