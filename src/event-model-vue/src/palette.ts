import type { EventModelElementKind } from './types'

/**
 * The canonical Event Modeling / Event Storming sticky-note colours, mirroring
 * `JasperFx.Events.EventModeling.EventModelPalette.ColorFor`.
 *
 * Mirrored rather than fetched so the component can render a descriptor that arrived as a
 * plain JSON file with no server behind it. `palette.spec.ts` pins every value, because a
 * drifted colour is the kind of thing that looks fine in isolation and only shows up as
 * "CritterWatch and the console disagree" — the exact failure this package exists to prevent.
 *
 * These are the LIGHT palette, and the defaults: the canvas draws them unless a host sets a
 * `--em-kind-*` custom property or switches the dark palette on (jasperfx#1378).
 */
export const EVENT_MODEL_PALETTE: Record<EventModelElementKind, string> = {
  Trigger: '#FFFFFF',
  Command: '#5B9BD5',
  Handler: '#5B9BD5',
  Aggregate: '#FFF2A8',
  Event: '#F5A623',
  Message: '#5B9BD5',
  Projection: '#7ED321',
  ReadModel: '#7ED321',
  ExternalSystem: '#F8BBD0',
  Hotspot: '#E91E63',
  // jasperfx#1298 — a named screen: white like the trigger it belongs to, told apart by its frame.
  Screen: '#FFFFFF'
}

/** The upstream neutral, for a kind this package does not know. */
export const UNKNOWN_KIND_COLOR = '#CCCCCC'

/** Hex colour for an element kind. Unknown kinds fall back to the upstream neutral. */
export function colorFor(kind: EventModelElementKind): string {
  return EVENT_MODEL_PALETTE[kind] ?? UNKNOWN_KIND_COLOR
}

/**
 * Kinds the upstream palette documents as drawn with a treatment rather than a solid fill:
 * a handler and a projection are outlined, a (non-event) message is dashed.
 */
export const OUTLINED_KINDS: readonly EventModelElementKind[] = ['Handler', 'Projection'] as const
export const DASHED_KINDS: readonly EventModelElementKind[] = ['Message'] as const

/** Text colour that stays legible on a given sticky. White and pale yellow need dark ink. */
export function inkFor(kind: EventModelElementKind): string {
  return kind === 'Trigger' || kind === 'Aggregate' || kind === 'Screen' ? '#1F2933' : '#0B1F33'
}

// ------------------------------------------------------------------ jasperfx#1378: theming

/**
 * How the canvas picks its palette (the `theme` prop).
 *
 * - absent: follow the host. The dark palette is on when an ancestor carries the `dark` class or
 *   `data-theme="dark"` (the convention Bobcat's console, critterstack, Element Plus, VitePress and
 *   Tailwind share), and the light palette otherwise.
 * - `light` / `dark`: that palette, whatever the host's root says. For a light island on a dark page
 *   and the other way round.
 * - `auto`: follow the operating system's `prefers-color-scheme`.
 */
export type EventModelTheme = 'light' | 'dark' | 'auto'

/**
 * The dark palette: the same kinds told apart by the same hues, dimmed so a white trigger does not
 * glare off a dark page, with every ink at WCAG AA (4.5:1) or better on its fill. `palette.spec.ts`
 * pins it to the `<style>` block that applies it.
 */
export const EVENT_MODEL_DARK_PALETTE: Record<EventModelElementKind, string> = {
  Trigger: '#3A424D',
  Command: '#4F8FCC',
  Handler: '#4F8FCC',
  Aggregate: '#D8CA7A',
  Event: '#E0961F',
  Message: '#4F8FCC',
  Projection: '#6DB51C',
  ReadModel: '#6DB51C',
  ExternalSystem: '#D79AB0',
  Hotspot: '#D81B60',
  Screen: '#3A424D'
}

/** The dark palette's neutral, for a kind this package does not know. */
export const UNKNOWN_KIND_DARK_COLOR = '#8B949E'

/** Text colour on a dark-palette sticky. The slate trigger and screen and the magenta hotspot take light ink. */
export function darkInkFor(kind: EventModelElementKind): string {
  if (kind === 'Trigger' || kind === 'Screen') return '#E6EDF3'
  if (kind === 'Hotspot') return '#FFFFFF'
  if (kind === 'Aggregate') return '#1F2933'
  return '#0B1F33'
}

/**
 * The custom-property stem for a kind: `ReadModel` → `read-model`, so its fill is
 * `--em-kind-read-model` and its ink `--em-kind-read-model-ink`. A kind this package does not know
 * is `unknown`.
 */
export function kindToken(kind: EventModelElementKind): string {
  if (!Object.prototype.hasOwnProperty.call(EVENT_MODEL_PALETTE, kind)) return 'unknown'
  return kind.replace(/([a-z])([A-Z])/g, '$1-$2').toLowerCase()
}

/**
 * The colour a card of this kind is drawn with, as CSS: the host's `--em-kind-*` when it set one,
 * else the active palette's (the dark palette sets `--_em-kind-*` on the canvas), else the light hex.
 * With neither property set the light hex is what resolves, which is why a light host renders as it
 * did before the palette became themeable.
 */
export function kindColorVar(kind: EventModelElementKind): string {
  const token = kindToken(kind)
  return `var(--em-kind-${token}, var(--_em-kind-${token}, ${colorFor(kind)}))`
}

/** The ink a card of this kind is written in, as CSS, resolved the same way as `kindColorVar`. */
export function kindInkVar(kind: EventModelElementKind): string {
  const token = kindToken(kind)
  return `var(--em-kind-${token}-ink, var(--_em-kind-${token}-ink, ${inkFor(kind)}))`
}

/** A colour the canvas draws that is not a kind's: a verdict, a finding, a column's wash. */
export interface EventModelThemeToken {
  /** The custom property a host sets, e.g. `--em-status-passed`. */
  name: string
  /** The light palette's value, and the default. */
  light: string
  /** The dark palette's value. */
  dark: string
  /** What it paints. */
  paints: string
}

/**
 * Every non-kind colour the canvas draws, by custom property. The kind colours are
 * `--em-kind-<kind>` and `--em-kind-<kind>-ink` (`kindToken`). Two more have no default and are
 * the host's alone: `--em-canvas-bg` (the canvas's background, transparent unless set) and
 * `--em-ink` (its text and line colour, inherited from the host unless set).
 */
export const EVENT_MODEL_THEME_TOKENS: readonly EventModelThemeToken[] = [
  { name: '--em-status-passed', light: '#46a758', dark: '#5cc46e', paints: 'a slice, spec badge, rule or example whose specifications passed' },
  { name: '--em-status-failed', light: '#e5484d', dark: '#f2676b', paints: 'a slice, spec badge, rule or example with a failing specification' },
  { name: '--em-status-drift', light: '#e8930c', dark: '#f0a63a', paints: 'a slice whose specification has not run, or has no specification' },
  { name: '--em-finding', light: '#e91e63', dark: '#f0508a', paints: 'outlines and marks for findings: disagreements, collisions, inferred hints, pattern violations, rule findings, unsupplied fields' },
  { name: '--em-question', light: '#d93025', dark: '#d93025', paints: 'an Example Mapping question: the red card and the header count' },
  { name: '--em-question-ink', light: '#fff', dark: '#fff', paints: 'the text on a question' },
  { name: '--em-query-rule', light: '#7ed321', dark: '#6db51c', paints: 'the dotted rule of a Query column' },
  { name: '--em-query-wash', light: 'rgba(126, 211, 33, 0.06)', dark: 'rgba(109, 181, 28, 0.1)', paints: 'the wash over a Query column' },
  { name: '--em-dcb-rule', light: '#e0c84a', dark: '#d8ca7a', paints: 'the dotted rule of a column inside a consistency boundary' },
  { name: '--em-dcb-wash', light: 'rgba(255, 242, 168, 0.12)', dark: 'rgba(216, 202, 122, 0.1)', paints: 'the wash over a column inside a consistency boundary' },
  { name: '--em-screen-frame', light: '#1f2933', dark: '#c9d1d9', paints: 'the inner frame of a Screen card' },
  { name: '--em-example-strip', light: 'rgba(15, 23, 42, 0.02)', dark: 'rgba(255, 255, 255, 0.015)', paints: 'the wash under the example pills of a column' },
  { name: '--em-pill', light: '#ffffff', dark: '#1d1f23', paints: 'the fill of a pill' },
  { name: '--em-pill-edge', light: '#d5d1c7', dark: '#3a3e45', paints: 'the border of a pill' },
  { name: '--em-example-dot-ring', light: '#c9cdd3', dark: '#50555e', paints: 'the ring of the dot of an example the host gave no run evidence for' },
  { name: '--em-edge', light: '#8c919a', dark: '#6f757e', paints: 'an edge inside a slice, and its arrowhead' },
  { name: '--em-link-event-triggers', light: '#d97706', dark: '#f08a24', paints: 'an EventTriggers link between slices, and its arrowhead' },
  { name: '--em-link-message-triggers', light: '#7b5be4', dark: '#9b84ff', paints: 'a MessageTriggers link between slices, and its arrowhead' },
  { name: '--em-link-event-consumed', light: '#f29d0c', dark: '#f5a524', paints: 'an EventConsumed link between slices, and its arrowhead' },
  { name: '--em-link-read-model-read', light: '#2f9e5b', dark: '#3fbf74', paints: 'a ReadModelRead link between slices, and its arrowhead' },
  { name: '--em-accent', light: '#4f46e5', dark: '#8f8aff', paints: 'the selection: its lit lines and their arrowheads, a selected card\'s ring and slice, and the chapter bands' },
  { name: '--em-card-ground', light: '#ffffff', dark: '#1d1f23', paints: 'the ground a card\'s tint is mixed over, and an outlined card\'s fill' },
  { name: '--em-card-text', light: '#1f2933', dark: '#e6edf3', paints: 'the text colour a card\'s ink and edge are mixed toward' },
  { name: '--em-card-shadow', light: 'rgba(17, 24, 39, 0.08)', dark: 'rgba(0, 0, 0, 0.35)', paints: 'a card\'s shadow' },
  { name: '--em-lane-wireframe', light: 'rgba(120, 113, 108, 0.035)', dark: 'rgba(255, 255, 255, 0.02)', paints: 'the tint of the wireframe lane' },
  { name: '--em-lane-command', light: 'rgba(59, 130, 246, 0.03)', dark: 'rgba(96, 165, 250, 0.04)', paints: 'the tint of the command and read-model lanes' },
  { name: '--em-lane-event', light: 'rgba(245, 159, 0, 0.045)', dark: 'rgba(245, 165, 36, 0.045)', paints: 'the tint of the event lane' },
  { name: '--em-pill-ink', light: '#61666f', dark: '#a3a8b0', paints: 'the text of a slice pattern pill' },
  { name: '--em-drift-ink', light: '#1f2933', dark: '#1f2933', paints: 'the text on an amber delivery or ordering badge, whose declaration the configuration does not keep' }
]

const CAPTIONS: Partial<Record<EventModelElementKind, string>> = {
  ReadModel: 'Read model',
  ExternalSystem: 'External system'
}

/** The kind's name as a card's head line gives it: the words of the board, not the enum. */
export function captionFor(kind: EventModelElementKind): string {
  return CAPTIONS[kind] ?? kind
}
