import { ChangeDetectionStrategy, Component, computed, inject, input } from '@angular/core'
import { DomSanitizer } from '@angular/platform-browser'
import {
  ChevronDown,
  ChevronRight,
  Command,
  Folder,
  FolderPlus,
  Images,
  Layers,
  Loader,
  Minus,
  Moon,
  PanelLeft,
  Plus,
  RefreshCw,
  Search,
  SlidersHorizontal,
  Sparkles,
  Star,
  Sun,
  X,
} from 'lucide'

type IconNode = [tag: string, attrs: Record<string, string | number | undefined>][]

/** Static map: only the icons we use end up in the bundle. */
const ICONS = {
  'chevron-down': ChevronDown,
  'chevron-right': ChevronRight,
  command: Command,
  folder: Folder,
  'folder-plus': FolderPlus,
  photos: Images,
  collection: Layers,
  loader: Loader,
  minus: Minus,
  moon: Moon,
  sidebar: PanelLeft,
  plus: Plus,
  refresh: RefreshCw,
  search: Search,
  smart: SlidersHorizontal,
  ai: Sparkles,
  star: Star,
  sun: Sun,
  x: X,
} satisfies Record<string, IconNode>

export type IconName = keyof typeof ICONS

/** An icon's inner SVG elements (from the static map, never user input). */
function iconBody(name: IconName): string {
  return (ICONS[name] ?? [])
    .map(
      ([tag, attrs]) =>
        `<${tag} ${Object.entries(attrs)
          .map(([k, v]) => `${k}="${v}"`)
          .join(' ')}/>`,
    )
    .join('')
}

@Component({
  selector: 'y-icon',
  changeDetection: ChangeDetectionStrategy.OnPush,
  host: { class: 'inline-flex shrink-0', 'aria-hidden': 'true' },
  template: `<svg
    xmlns="http://www.w3.org/2000/svg"
    [attr.width]="size()"
    [attr.height]="size()"
    viewBox="0 0 24 24"
    fill="none"
    stroke="currentColor"
    stroke-width="1.5"
    stroke-linecap="round"
    stroke-linejoin="round"
    [innerHTML]="body()"
  ></svg>`,
})
export class Icon {
  private readonly sanitizer = inject(DomSanitizer)

  readonly name = input.required<IconName>()
  readonly size = input(16)

  // Icon markup comes from the static map above, never from user input.
  protected readonly body = computed(() => this.sanitizer.bypassSecurityTrustHtml(iconBody(this.name())))
}
