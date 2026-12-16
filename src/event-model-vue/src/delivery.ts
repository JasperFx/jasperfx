import type {
  DeliveryGuarantee,
  EventModelDescriptor,
  EventModelElement,
  MessageDeliveryDescriptor,
  MessageOrdering,
  TypeDescriptor
} from './types'

/**
 * jasperfx#1438 — a message's delivery guarantee and ordering, as badges on its card.
 *
 * Pure: the view asks `badgesFor(model, element)` and draws what comes back. A badge's `state` is how sure
 * the model is: `declared` (declared, and the configuration as built delivers it, or nothing was observed
 * yet), `inferred` (nothing declared: what the configuration delivers is the model's answer) or
 * `disagreement` (declared, and the configuration delivers something else). `label` is the whole story in
 * words, for the tooltip and the accessible name, so the glyph is never the only signal.
 */

/** How sure the model is of a badge's value. Drawn solid, outlined and amber. */
export type BadgeState = 'declared' | 'inferred' | 'disagreement'

/** The glyph each guarantee is drawn with. FireAndForget is a dashed "send" arrow. */
export const DELIVERY_GLYPH: Readonly<Record<DeliveryGuarantee, string>> = {
  AtMostOnce: '≤1',
  AtLeastOnce: '≥1',
  EffectivelyOnce: '=1',
  FireAndForget: '⇢'
}

/** The guarantees in words, for tooltips and the legend. */
export const DELIVERY_TEXT: Readonly<Record<DeliveryGuarantee, string>> = {
  AtMostOnce: 'at most once',
  AtLeastOnce: 'at least once',
  EffectivelyOnce: 'effectively once',
  FireAndForget: 'fire and forget'
}

/** The glyph a sequential message is drawn with. */
export const SEQUENTIAL_GLYPH = '1·2·3'

/** The delivery badge on a message's card. */
export interface DeliveryBadge {
  guarantee: DeliveryGuarantee
  glyph: string
  state: BadgeState
  /** Tooltip and accessible name: the declared value, the inferred value, and the endpoint or note. */
  label: string
}

/** The ordering badge on a message's card. Never drawn for `Unordered`. */
export interface OrderingBadge {
  ordering: Exclude<MessageOrdering, 'Unordered'>
  key: string | null
  /** `1·2·3` for Sequential, `by {Member}` for OrderedBy. */
  text: string
  state: BadgeState
  label: string
}

/** What a message card shows of its delivery. Null when it shows nothing. */
export interface MessageBadges {
  messageType: string
  delivery: DeliveryBadge | null
  ordering: OrderingBadge | null
}

/** The element kinds that are messages: a command sent to a handler, a message a slice publishes. */
const MESSAGE_KINDS = new Set(['Command', 'Message'])

function sameType(a: TypeDescriptor, b: TypeDescriptor): boolean {
  // A type declared by name has no assembly; it is the same type as a real one with that name
  if (!a.assemblyName || !b.assemblyName) return a.name === b.name
  return (a.fullName ?? a.name) === (b.fullName ?? b.name)
}

/** The delivery the model declares or observed for the message a card renders, or null. */
export function messageDeliveryFor(
  model: EventModelDescriptor,
  element: EventModelElement
): MessageDeliveryDescriptor | null {
  if (!MESSAGE_KINDS.has(element.kind)) return null
  const messages = model.messages ?? []
  if (messages.length === 0) return null

  return (
    messages.find((m) =>
      element.type ? sameType(m.messageType, element.type) : m.messageType.name === element.label
    ) ?? null
  )
}

/**
 * Whether a configuration that delivers `inferred` keeps the `declared` guarantee. A guarantee is a floor
 * (JasperFx 3.29.1): FireAndForget is kept by anything, AtLeastOnce by AtLeastOnce or EffectivelyOnce, and
 * EffectivelyOnce by itself. The exception is AtMostOnce, kept only by AtMostOnce, since any redelivery can
 * process a message twice. The rule `MessageDeliveryDescriptor.InferredSatisfies` applies.
 */
export function inferredKeepsGuarantee(declared: DeliveryGuarantee, inferred: DeliveryGuarantee): boolean {
  switch (declared) {
    case 'FireAndForget':
      return true
    case 'AtLeastOnce':
      return inferred === 'AtLeastOnce' || inferred === 'EffectivelyOnce'
    default:
      return declared === inferred
  }
}

/** Whether an inferred ordering keeps a declared one: Sequential keeps any, the same key keeps OrderedBy. */
export function inferredKeepsOrdering(
  declared: MessageOrdering,
  declaredKey: string | null | undefined,
  inferred: MessageOrdering,
  inferredKey: string | null | undefined
): boolean {
  if (declared === 'Unordered') return true
  if (declared === 'Sequential') return inferred === 'Sequential'
  if (inferred === 'Sequential') return true
  if (inferred !== 'OrderedBy') return false
  if (!declaredKey || !inferredKey) return true
  return declaredKey.trim().toLowerCase() === inferredKey.trim().toLowerCase()
}

function hasDisagreement(model: EventModelDescriptor, name: string, kind: 'Delivery' | 'Ordering'): boolean {
  return (model.hotspots ?? []).some((h) => h.messageDisagreement === kind && h.messageType === name)
}

function orderingText(ordering: MessageOrdering, key: string | null | undefined): string {
  if (ordering === 'Sequential') return 'sequential'
  if (ordering === 'OrderedBy') return key ? `ordered by ${key}` : 'ordered by key'
  return 'unordered'
}

function deliveryBadge(model: EventModelDescriptor, message: MessageDeliveryDescriptor): DeliveryBadge | null {
  const declared = message.guarantee ?? null
  const inferred = message.inferredGuarantee ?? null
  const note = message.inferredGuaranteeNote
  const name = message.messageType.name

  if (declared) {
    const disagrees =
      (inferred !== null && !inferredKeepsGuarantee(declared, inferred)) || hasDisagreement(model, name, 'Delivery')
    if (disagrees) {
      const configured = inferred ? `the configuration delivers ${DELIVERY_TEXT[inferred]}` : 'the sources disagree'
      return {
        guarantee: declared,
        glyph: DELIVERY_GLYPH[declared],
        state: 'disagreement',
        label: `Delivery of ${name}: declared ${DELIVERY_TEXT[declared]}, but ${configured}${note ? ` (${note})` : ''}`
      }
    }

    return {
      guarantee: declared,
      glyph: DELIVERY_GLYPH[declared],
      state: 'declared',
      label: !inferred
        ? `Delivery of ${name}: ${DELIVERY_TEXT[declared]}, declared; nothing observed yet`
        : inferred === declared
          ? `Delivery of ${name}: ${DELIVERY_TEXT[declared]}, declared and delivered by the configuration`
          : `Delivery of ${name}: ${DELIVERY_TEXT[declared]}, declared; the configuration delivers more, ${DELIVERY_TEXT[inferred]}`
    }
  }

  if (!inferred) return null
  return {
    guarantee: inferred,
    glyph: DELIVERY_GLYPH[inferred],
    state: 'inferred',
    label: `Delivery of ${name}: ${DELIVERY_TEXT[inferred]}, inferred from the configuration${note ? ` (${note})` : ''}`
  }
}

function orderingBadge(model: EventModelDescriptor, message: MessageDeliveryDescriptor): OrderingBadge | null {
  const declared = message.ordering ?? 'Unordered'
  const inferred = message.inferredOrdering ?? null
  const note = message.inferredOrderingNote
  const name = message.messageType.name

  const badge = (ordering: MessageOrdering, key: string | null | undefined, state: BadgeState, label: string) =>
    ordering === 'Unordered'
      ? null
      : {
          ordering,
          key: ordering === 'OrderedBy' ? (key ?? null) : null,
          text: ordering === 'Sequential' ? SEQUENTIAL_GLYPH : `by ${key ?? 'key'}`,
          state,
          label
        }

  if (declared !== 'Unordered') {
    const disagrees =
      (inferred !== null && !inferredKeepsOrdering(declared, message.orderingKey, inferred, message.inferredOrderingKey)) ||
      hasDisagreement(model, name, 'Ordering')
    if (disagrees) {
      const configured = inferred
        ? `the configuration is ${orderingText(inferred, message.inferredOrderingKey)}`
        : 'the sources disagree'
      return badge(
        declared,
        message.orderingKey,
        'disagreement',
        `Ordering of ${name}: declared ${orderingText(declared, message.orderingKey)}, but ${configured}${note ? ` (${note})` : ''}`
      )
    }

    return badge(
      declared,
      message.orderingKey,
      'declared',
      inferred
        ? `Ordering of ${name}: ${orderingText(declared, message.orderingKey)}, declared and kept by the configuration`
        : `Ordering of ${name}: ${orderingText(declared, message.orderingKey)}, declared; nothing observed yet`
    )
  }

  if (!inferred) return null
  return badge(
    inferred,
    message.inferredOrderingKey,
    'inferred',
    `Ordering of ${name}: ${orderingText(inferred, message.inferredOrderingKey)}, inferred from the configuration${note ? ` (${note})` : ''}`
  )
}

/**
 * The badges a message card shows: a delivery badge when the message crosses a queue, a transport or a commit
 * boundary (something declared a guarantee for it, or a source observed an endpoint it goes through), and an
 * ordering badge when its order is anything but Unordered. Null for a card that is not a message, and for a
 * message that stays in the process, which shows nothing.
 */
export function badgesFor(model: EventModelDescriptor, element: EventModelElement): MessageBadges | null {
  const message = messageDeliveryFor(model, element)
  if (!message) return null

  const delivery = deliveryBadge(model, message)
  const ordering = orderingBadge(model, message)
  if (!delivery && !ordering) return null

  return { messageType: message.messageType.name, delivery, ordering }
}

/** Whether any message of the model has something to show: what decides whether the legend is drawn. */
export function hasDeliveryBadges(model: EventModelDescriptor): boolean {
  return (model.messages ?? []).some(
    (m) =>
      m.guarantee != null ||
      m.inferredGuarantee != null ||
      (m.ordering ?? 'Unordered') !== 'Unordered' ||
      (m.inferredOrdering ?? 'Unordered') !== 'Unordered'
  )
}
