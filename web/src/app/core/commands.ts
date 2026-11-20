import { Injectable } from '@angular/core'
import { IconName } from '../ui/icon'

export interface Command {
  id: string
  label: string
  /** Palette grouping ('View', 'Library', 'App'…). */
  group: string
  icon?: IconName
  /**
   * e.g. 'Ctrl+K', 'P', '3', 'Shift+P'. Never Ctrl+Alt (AltGr on Czech) and never a key that needs AltGr.
   * Digits mean the physical key (Czech types ěšč… there without Shift), letters the typed character.
   */
  shortcut?: string
  /** More combos that do the same, listed in the tooltip after the main one. */
  also?: string[]
  /** Shortcut handled by the focused component (e.g. arrows in the grid), not by the global dispatcher. */
  local?: boolean
  when?: () => boolean
  run: () => void
}

/**
 * Single source of truth for actions (docs/ui.md §1): shortcuts, buttons, tooltips, the Ctrl+K palette and
 * context menus all render from here, so nothing is reachable only one way.
 */
@Injectable({ providedIn: 'root' })
export class Commands {
  private readonly commands = new Map<string, Command>()

  register(...commands: Command[]) {
    for (const c of commands) this.commands.set(c.id, c)
  }

  execute(id: string): boolean {
    const c = this.commands.get(id)
    if (!c || (c.when && !c.when())) return false
    c.run()
    return true
  }

  /** Commands available right now (their `when` holds), for the palette. */
  list(): Command[] {
    return [...this.commands.values()].filter((c) => !c.when || c.when())
  }

  tooltip(id: string): string {
    const c = this.commands.get(id)
    if (!c) return ''
    const keys = [c.shortcut, ...(c.also ?? [])].filter(Boolean)
    return keys.length ? `${c.label} · ${keys.join(' or ')}` : c.label
  }

  /** Global keydown dispatch. Returns true when the event was consumed. */
  handleKey(e: KeyboardEvent): boolean {
    const combo = comboOf(e)
    // Single keys (P, 3, Space…) and the editing combos (Ctrl+Z, Ctrl+A…) belong to whatever text field
    // has focus; other Ctrl combos (Ctrl+K) still work there.
    if (isTextField(e.target) && ((!e.ctrlKey && !e.metaKey) || TEXT_COMBOS.has(combo))) return false
    for (const c of this.commands.values()) {
      const match = c.shortcut === combo || !!c.also?.includes(combo)
      if (!c.local && match && (!c.when || c.when())) {
        e.preventDefault()
        e.stopPropagation()
        c.run()
        return true
      }
    }
    return false
  }
}

/**
 * 'Ctrl+Shift+E', 'P', '3'. Digits come from the physical key (`code`), so the digit row works on
 * layouts where it types letters without Shift (Czech: + ě š č ř ž ý á í é), and the numpad counts too.
 * Everything else comes from the typed character (`key`), so P is P on QWERTY and QWERTZ alike.
 */
export function comboOf(
  e: Pick<KeyboardEvent, 'key' | 'code' | 'ctrlKey' | 'metaKey' | 'altKey' | 'shiftKey'>,
): string {
  const parts: string[] = []
  if (e.ctrlKey || e.metaKey) parts.push('Ctrl')
  if (e.altKey) parts.push('Alt')
  if (e.shiftKey) parts.push('Shift')
  const digit = /^(?:Digit|Numpad)(\d)$/.exec(e.code)
  const key = digit ? digit[1] : (PHYSICAL[e.code] ?? (e.key.length === 1 ? e.key.toUpperCase() : e.key))
  parts.push(key === ' ' ? 'Space' : key)
  return parts.join('+')
}

/** What a text field does itself. */
const TEXT_COMBOS = new Set(['Ctrl+Z', 'Ctrl+Y', 'Ctrl+Shift+Z', 'Ctrl+A', 'Ctrl+C', 'Ctrl+V', 'Ctrl+X'])

/** Keys taken by position like the digits: on Czech, '-' and '=' live elsewhere or need Shift/AltGr. */
const PHYSICAL: Record<string, string> = {
  Minus: '-',
  Equal: '=',
  NumpadSubtract: '-',
  NumpadAdd: '=',
}

function isTextField(target: EventTarget | null): boolean {
  if (!(target instanceof HTMLElement)) return false
  if (target.isContentEditable || target instanceof HTMLTextAreaElement) return true
  return target instanceof HTMLInputElement && !['checkbox', 'radio', 'range', 'button'].includes(target.type)
}
