import type { EventModelEdge, EventModelElement, EventModelElementKind, EventModelSliceDescriptor } from './types'

/**
 * The element kinds the implementation view adds to an Event Modeling board: how the code does it, rather than
 * what the domain says. A handler carries a command to its events and a projection carries events to a read model;
 * an aggregate is the stream a decision runs against, which the stream rows still name; a message is what the code
 * sends on, as against the facts it records.
 *
 * Hidden by `EventModelView` in the behaviour view, through `layoutEventModel`'s `hiddenKinds`, so a domain
 * expert reads screens, commands, events and read models with the arrows still joining them.
 */
export const TECHNICAL_KINDS: readonly EventModelElementKind[] = ['Handler', 'Aggregate', 'Message', 'Projection'] as const

/**
 * Whether an element is somebody asking for an answer: a named screen, or the trigger of a slice a person or a
 * caller starts. The trigger of an automation, or of a scheduled job, is the processor rather than a screen.
 */
function asksForAnswer(slice: EventModelSliceDescriptor, element: EventModelElement): boolean {
  if (element.kind === 'Screen') return true
  if (element.kind !== 'Trigger') return false
  return slice.pattern !== 'Automation' && slice.triggerKind !== 'JobScheduler'
}

/**
 * A slice's edges as they are drawn when the cards of `hiddenKinds` are not.
 *
 * - **A path through hidden cards becomes one edge** between the drawn cards at its ends: Event → Projection →
 *   ReadModel is drawn as Event → ReadModel, and Command → Handler → Event as Command → Event.
 * - **A path that ends at a hidden card draws nothing**, as Handler → Aggregate does.
 * - **In a `Query` slice, a hidden card a screen calls answers that screen.** The descriptor draws a query as the
 *   code runs it, Trigger → Handler ← ReadModel; drawn without the handler that is ReadModel → Trigger, the arrow
 *   the descriptor itself draws for a query that has no handler. Only a screen or a trigger a caller starts is
 *   answered, never an external system or an automation that calls a handler.
 *
 * Edges keep the descriptor's order, each pair is drawn once, a loop among hidden cards is followed once, and a
 * path back to where it started draws nothing. With nothing hidden this is the descriptor's own list, unchanged.
 *
 * Pure and exported for the reason `streamRowPlan` is: what a hidden card's arrows mean is a claim about the
 * model, so a host and a test should ask the function the layout asks. An end the slice does not declare counts
 * as drawn here; the layout drops an edge to a card it did not place, as it always has.
 */
export function bridgedEdges(
  slice: EventModelSliceDescriptor,
  hiddenKinds: ReadonlySet<EventModelElementKind>
): EventModelEdge[] {
  const edges = slice.edges ?? []
  if (hiddenKinds.size === 0) return [...edges]

  const elements = slice.elements ?? []
  const hiddenIds = new Set(elements.filter((e) => hiddenKinds.has(e.kind)).map((e) => e.id))

  const next = new Map<string, string[]>()
  const follow = (from: string, to: string) => {
    const list = next.get(from)
    if (list) list.push(to)
    else next.set(from, [to])
  }
  for (const edge of edges) follow(edge.fromId, edge.toId)

  if (slice.pattern === 'Query') {
    const asking = new Set(elements.filter((e) => asksForAnswer(slice, e)).map((e) => e.id))
    for (const edge of edges) {
      // The answer goes back to whoever asked.
      if (asking.has(edge.fromId) && hiddenIds.has(edge.toId)) follow(edge.toId, edge.fromId)
    }
  }

  const drawn: EventModelEdge[] = []
  const seen = new Set<string>()
  for (const edge of edges) {
    if (hiddenIds.has(edge.fromId)) continue

    // Walk on through hidden cards until each branch reaches a drawn one.
    const passed = new Set<string>()
    const walk = (id: string) => {
      if (!hiddenIds.has(id)) {
        const key = `${edge.fromId}\u0000${id}`
        if (id !== edge.fromId && !seen.has(key)) {
          seen.add(key)
          drawn.push({ fromId: edge.fromId, toId: id })
        }
        return
      }
      if (passed.has(id)) return
      passed.add(id)
      for (const to of next.get(id) ?? []) walk(to)
    }
    walk(edge.toId)
  }

  return drawn
}
