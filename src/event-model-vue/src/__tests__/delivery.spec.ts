import { mount } from '@vue/test-utils'
import { describe, expect, it } from 'vitest'
import EventModelView from '../EventModelView.vue'
import {
  badgesFor,
  hasDeliveryBadges,
  inferredKeepsGuarantee,
  inferredKeepsOrdering,
  messageDeliveryFor,
  DELIVERY_GLYPH,
  SEQUENTIAL_GLYPH
} from '../delivery'
import { layoutEventModel } from '../layout'
import type { EventModelDescriptor, EventModelElement, MessageDeliveryDescriptor } from '../types'
import { geometryOf } from './exampleMapping.helpers'
import { withdrawFundsModel } from './fixtures'

/**
 * jasperfx#1438 — a message's delivery guarantee and ordering, as badges on its card: solid when declared,
 * outlined when only inferred from the configuration, amber when the two disagree. A message that stays in the
 * process shows nothing, and a model without messages is drawn exactly as before.
 */

const WITHDRAW = { name: 'WithdrawFunds', fullName: 'Bank.WithdrawFunds' }
const NOTIFY = { name: 'NotifyBranch', fullName: 'Bank.NotifyBranch' }

/** The banking fixture, with a published message on the command slice and the given deliveries. */
function modelWith(messages: MessageDeliveryDescriptor[], extra: Partial<EventModelDescriptor> = {}): EventModelDescriptor {
  const model = withdrawFundsModel()
  const slice = model.slices![0]
  slice.elements = [
    ...slice.elements!,
    { id: 'WithdrawFunds/Message/Bank.NotifyBranch', kind: 'Message', lane: 'Command', label: 'NotifyBranch', type: NOTIFY }
  ]
  slice.edges = [
    ...slice.edges!,
    { fromId: 'WithdrawFunds/Handler/Bank.AccountHandler', toId: 'WithdrawFunds/Message/Bank.NotifyBranch' }
  ]
  return { ...model, messages, ...extra }
}

const element = (kind: EventModelElement['kind'], type = NOTIFY): EventModelElement => ({
  id: `x/${kind}`,
  kind,
  lane: 'Command',
  label: type.name,
  type
})

describe('delivery and ordering badges, computed (jasperfx#1438)', () => {
  it('finds the delivery of a message or command card, and of no other kind', () => {
    const model = modelWith([{ messageType: NOTIFY, guarantee: 'AtLeastOnce' }])

    expect(messageDeliveryFor(model, element('Message'))?.guarantee).toBe('AtLeastOnce')
    expect(messageDeliveryFor(model, element('Command', WITHDRAW))).toBeNull()
    expect(messageDeliveryFor(model, element('Event'))).toBeNull()
    // a message declared by name meets the real type
    expect(messageDeliveryFor(modelWith([{ messageType: { name: 'NotifyBranch' }, guarantee: 'AtMostOnce' }]), element('Message'))?.guarantee).toBe(
      'AtMostOnce'
    )
  })

  it('draws each guarantee with its own glyph', () => {
    expect(DELIVERY_GLYPH).toEqual({ AtMostOnce: '≤1', AtLeastOnce: '≥1', EffectivelyOnce: '=1', FireAndForget: '⇢' })
  })

  it('is solid when declared and confirmed by the configuration, or declared with nothing observed', () => {
    const confirmed = badgesFor(
      modelWith([{ messageType: NOTIFY, guarantee: 'AtLeastOnce', inferredGuarantee: 'AtLeastOnce', guaranteeSource: 'DeclaredAndInferred' }]),
      element('Message')
    )!
    expect(confirmed.delivery).toMatchObject({ guarantee: 'AtLeastOnce', glyph: '≥1', state: 'declared' })
    expect(confirmed.delivery!.label).toBe('Delivery of NotifyBranch: at least once, declared and delivered by the configuration')

    const unobserved = badgesFor(modelWith([{ messageType: NOTIFY, guarantee: 'EffectivelyOnce' }]), element('Message'))!
    expect(unobserved.delivery).toMatchObject({ glyph: '=1', state: 'declared' })
    expect(unobserved.delivery!.label).toBe('Delivery of NotifyBranch: effectively once, declared; nothing observed yet')

    // EffectivelyOnce keeps a declared AtLeastOnce
    expect(
      badgesFor(modelWith([{ messageType: NOTIFY, guarantee: 'AtLeastOnce', inferredGuarantee: 'EffectivelyOnce' }]), element('Message'))!
        .delivery!.state
    ).toBe('declared')

    // A guarantee is a floor (JasperFx 3.29.1): a stronger configuration keeps it, and the label shows the overhead
    const stronger = badgesFor(
      modelWith([{ messageType: NOTIFY, guarantee: 'FireAndForget', inferredGuarantee: 'AtLeastOnce', guaranteeSource: 'DeclaredAndInferred' }]),
      element('Message')
    )!
    expect(stronger.delivery).toMatchObject({ guarantee: 'FireAndForget', state: 'declared' })
    expect(stronger.delivery!.label).toBe(
      'Delivery of NotifyBranch: fire and forget, declared; the configuration delivers more, at least once'
    )

    // ...except AtMostOnce, which a durable route breaks
    expect(
      badgesFor(modelWith([{ messageType: NOTIFY, guarantee: 'AtMostOnce', inferredGuarantee: 'AtLeastOnce' }]), element('Message'))!
        .delivery!.state
    ).toBe('disagreement')
  })

  it('is outlined when only inferred, and says so', () => {
    const badges = badgesFor(
      modelWith([
        {
          messageType: NOTIFY,
          inferredGuarantee: 'FireAndForget',
          inferredGuaranteeNote: 'the listener on local://branch is buffered',
          guaranteeSource: 'Inferred'
        }
      ]),
      element('Message')
    )!
    expect(badges.delivery).toMatchObject({ guarantee: 'FireAndForget', glyph: '⇢', state: 'inferred' })
    expect(badges.delivery!.label).toBe(
      'Delivery of NotifyBranch: fire and forget, inferred from the configuration (the listener on local://branch is buffered)'
    )
  })

  it('is amber when the declaration and the configuration disagree, naming both and the weak end', () => {
    const badges = badgesFor(
      modelWith([
        {
          messageType: NOTIFY,
          guarantee: 'AtLeastOnce',
          inferredGuarantee: 'FireAndForget',
          inferredGuaranteeNote: 'the sender on rabbitmq://queue/branch is buffered'
        }
      ]),
      element('Message')
    )!
    expect(badges.delivery).toMatchObject({ guarantee: 'AtLeastOnce', glyph: '≥1', state: 'disagreement' })
    expect(badges.delivery!.label).toBe(
      'Delivery of NotifyBranch: declared at least once, but the configuration delivers fire and forget (the sender on rabbitmq://queue/branch is buffered)'
    )
  })

  it('is amber when the model carries a delivery disagreement about the message', () => {
    const model = modelWith([{ messageType: NOTIFY, guarantee: 'AtMostOnce' }], {
      hotspots: [
        {
          origin: 'SourceDisagreement',
          text: 'Delivery of NotifyBranch: two Declared sources disagree — kept AtMostOnce, dropped AtLeastOnce',
          messageType: 'NotifyBranch',
          messageDisagreement: 'Delivery'
        }
      ]
    })
    expect(badgesFor(model, element('Message'))!.delivery!.state).toBe('disagreement')
  })

  it('shows ordering only when it is not Unordered: a sequence glyph, or a chip naming the key', () => {
    const sequential = badgesFor(modelWith([{ messageType: NOTIFY, ordering: 'Sequential' }]), element('Message'))!
    expect(sequential.delivery).toBeNull()
    expect(sequential.ordering).toMatchObject({ ordering: 'Sequential', text: SEQUENTIAL_GLYPH, state: 'declared' })

    const keyed = badgesFor(
      modelWith([{ messageType: NOTIFY, inferredOrdering: 'OrderedBy', inferredOrderingKey: 'BranchId', orderingSource: 'Inferred' }]),
      element('Message')
    )!
    expect(keyed.ordering).toMatchObject({ ordering: 'OrderedBy', key: 'BranchId', text: 'by BranchId', state: 'inferred' })

    const parallel = badgesFor(
      modelWith([{ messageType: NOTIFY, guarantee: 'AtMostOnce', ordering: 'Unordered', inferredOrdering: 'Unordered' }]),
      element('Message')
    )!
    expect(parallel.ordering).toBeNull()

    const broken = badgesFor(
      modelWith([{ messageType: NOTIFY, ordering: 'OrderedBy', orderingKey: 'BranchId', inferredOrdering: 'Unordered', inferredOrderingNote: 'the listener on local://branch processes in parallel' }]),
      element('Message')
    )!
    expect(broken.ordering).toMatchObject({ text: 'by BranchId', state: 'disagreement' })
    expect(broken.ordering!.label).toBe(
      'Ordering of NotifyBranch: declared ordered by BranchId, but the configuration is unordered (the listener on local://branch processes in parallel)'
    )
  })

  it('shows nothing for a message that stays in the process', () => {
    // An entry with nothing declared and nothing observed: no inferred value, nothing to say
    expect(badgesFor(modelWith([{ messageType: NOTIFY }]), element('Message'))).toBeNull()
    expect(badgesFor(withdrawFundsModel(), element('Message'))).toBeNull()
    expect(hasDeliveryBadges(withdrawFundsModel())).toBe(false)
    expect(hasDeliveryBadges(modelWith([{ messageType: NOTIFY }]))).toBe(false)
    expect(hasDeliveryBadges(modelWith([{ messageType: NOTIFY, inferredGuarantee: 'AtMostOnce' }]))).toBe(true)
  })

  it('keeps a declaration by the same rules JasperFx applies', () => {
    expect(inferredKeepsGuarantee('AtLeastOnce', 'EffectivelyOnce')).toBe(true)
    expect(inferredKeepsGuarantee('EffectivelyOnce', 'AtLeastOnce')).toBe(false)
    // A guarantee is a floor (JasperFx 3.29.1), except AtMostOnce, which any redelivery breaks
    expect(inferredKeepsGuarantee('FireAndForget', 'AtMostOnce')).toBe(true)
    expect(inferredKeepsGuarantee('FireAndForget', 'AtLeastOnce')).toBe(true)
    expect(inferredKeepsGuarantee('FireAndForget', 'EffectivelyOnce')).toBe(true)
    expect(inferredKeepsGuarantee('AtMostOnce', 'AtMostOnce')).toBe(true)
    expect(inferredKeepsGuarantee('AtMostOnce', 'AtLeastOnce')).toBe(false)
    expect(inferredKeepsGuarantee('AtMostOnce', 'EffectivelyOnce')).toBe(false)
    expect(inferredKeepsGuarantee('AtMostOnce', 'FireAndForget')).toBe(false)
    expect(inferredKeepsGuarantee('AtLeastOnce', 'AtMostOnce')).toBe(false)
    expect(inferredKeepsOrdering('Unordered', null, 'Unordered', null)).toBe(true)
    expect(inferredKeepsOrdering('Sequential', null, 'OrderedBy', 'X')).toBe(false)
    expect(inferredKeepsOrdering('OrderedBy', 'CartId', 'Sequential', null)).toBe(true)
    expect(inferredKeepsOrdering('OrderedBy', 'CartId', 'OrderedBy', 'cartid')).toBe(true)
    expect(inferredKeepsOrdering('OrderedBy', 'CartId', 'OrderedBy', 'CustomerId')).toBe(false)
    expect(inferredKeepsOrdering('OrderedBy', 'CartId', 'Unordered', null)).toBe(false)
  })
})

describe('delivery and ordering badges, drawn (jasperfx#1438)', () => {
  const drawn = () =>
    modelWith([
      {
        messageType: NOTIFY,
        guarantee: 'AtLeastOnce',
        inferredGuarantee: 'FireAndForget',
        inferredGuaranteeNote: 'the sender on rabbitmq://queue/branch is buffered',
        ordering: 'OrderedBy',
        orderingKey: 'BranchId',
        inferredOrdering: 'OrderedBy',
        inferredOrderingKey: 'BranchId'
      },
      {
        messageType: WITHDRAW,
        inferredGuarantee: 'AtMostOnce',
        inferredOrdering: 'Sequential',
        guaranteeSource: 'Inferred',
        orderingSource: 'Inferred'
      }
    ])

  it('draws the badges on the message card, with their state, words and accessible name', () => {
    const wrapper = mount(EventModelView, { props: { descriptor: drawn() } })

    const card = wrapper.find('.em-card[data-kind="Message"]')
    const delivery = card.find('[data-testid="delivery-badge"]')
    expect(delivery.text()).toBe('≥1')
    expect(delivery.attributes('data-guarantee')).toBe('AtLeastOnce')
    expect(delivery.attributes('data-state')).toBe('disagreement')
    expect(delivery.attributes('role')).toBe('img')
    expect(delivery.attributes('aria-label')).toContain('declared at least once, but the configuration delivers fire and forget')
    expect(delivery.attributes('title')).toBe(delivery.attributes('aria-label'))

    const ordering = card.find('[data-testid="ordering-badge"]')
    expect(ordering.text()).toBe('by BranchId')
    expect(ordering.attributes('data-state')).toBe('declared')

    // The card's own tooltip carries the words too
    expect(card.attributes('title')).toContain('Delivery of NotifyBranch: declared at least once')
    expect(card.attributes('title')).toContain('Ordering of NotifyBranch: ordered by BranchId, declared and kept by the configuration')
  })

  it('draws an inferred badge outlined on a command card, in the behaviour view too', () => {
    const wrapper = mount(EventModelView, { props: { descriptor: drawn(), technicalDetail: false } })

    expect(wrapper.find('.em-card[data-kind="Message"]').exists()).toBe(false)
    const command = wrapper.find('.em-card[data-kind="Command"]')
    expect(command.find('[data-testid="delivery-badge"]').attributes('data-state')).toBe('inferred')
    expect(command.find('[data-testid="delivery-badge"]').text()).toBe('≤1')
    expect(command.find('[data-testid="ordering-badge"]').text()).toBe(SEQUENTIAL_GLYPH)
  })

  it('draws a legend that says what the glyphs and the styles mean', () => {
    const wrapper = mount(EventModelView, { props: { descriptor: drawn() } })

    const legend = wrapper.find('[data-testid="delivery-legend"]')
    expect(legend.exists()).toBe(true)
    expect(legend.attributes('aria-label')).toBe('Delivery and ordering badges')
    const text = legend.text()
    for (const words of [
      'fire and forget',
      'at most once',
      'at least once',
      'effectively once',
      'sequential',
      'in order per key',
      'declared',
      'inferred from the configuration',
      'declared, but the configuration disagrees'
    ]) {
      expect(text).toContain(words)
    }
    expect(legend.findAll('[data-state="inferred"]').length).toBe(1)
    expect(legend.findAll('[data-state="disagreement"]').length).toBe(1)
  })

  it('draws nothing for a model without messages, and lays it out exactly as before', () => {
    const wrapper = mount(EventModelView, { props: { descriptor: withdrawFundsModel() } })
    expect(wrapper.find('[data-testid="card-delivery"]').exists()).toBe(false)
    expect(wrapper.find('[data-testid="delivery-legend"]').exists()).toBe(false)

    // Messages change no geometry: badges ride on the card's head line
    expect(geometryOf(layoutEventModel(drawn()))).toEqual(geometryOf(layoutEventModel(modelWith([]))))
  })

  it('draws nothing for a message that stays in the process', () => {
    const wrapper = mount(EventModelView, { props: { descriptor: modelWith([{ messageType: NOTIFY }]) } })
    expect(wrapper.find('[data-testid="card-delivery"]').exists()).toBe(false)
    expect(wrapper.find('[data-testid="delivery-legend"]').exists()).toBe(false)
  })
})
