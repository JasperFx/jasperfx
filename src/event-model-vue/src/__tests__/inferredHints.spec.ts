import { mount } from '@vue/test-utils'
import { describe, expect, it } from 'vitest'
import EventModelView from '../EventModelView.vue'
import { hiddenSliceNames, hotspotsOf } from '../filters'
import { layoutEventModel } from '../layout'
import { inferredHintsOf } from '../rules'
import { geometryOf } from './exampleMapping.helpers'
import { INFERRED_AGAINST, inferredHintModel, withdrawFundsModel } from './fixtures'

/**
 * jasperfx#1308 — a hint marked as a guess with `Inferred()`: it draws like the other hotspots on the slice,
 * and a model with no markers is laid out and drawn exactly as before.
 */
describe('inferred hints (jasperfx#1308)', () => {
  it('reads the markers off the descriptor, and none where the producer sent none', () => {
    const slice = inferredHintModel().slices![0]
    expect(inferredHintsOf(slice)).toEqual([
      { role: 'AggregateTypes', value: 'Account', type: { name: 'Account', fullName: 'Bank.Account' } }
    ])
    expect(inferredHintsOf(withdrawFundsModel().slices![0])).toEqual([])
    expect(inferredHintsOf(null)).toEqual([])
  })

  it('counts an inferred hint as a hotspot of its slice, so the findings filter keeps the slice', () => {
    const model = inferredHintModel()
    expect(hotspotsOf(model.slices![0]).map((h) => h.origin)).toEqual(['InferredHint'])

    const hidden = hiddenSliceNames(model, { hotspotsOnly: true })
    expect(hidden.has('WithdrawFunds')).toBe(false)
    // before the marker the slice carried no hotspot at all
    expect(hiddenSliceNames(withdrawFundsModel(), { hotspotsOnly: true }).has('WithdrawFunds')).toBe(true)
  })

  it('draws the hint as a hotspot card in the wireframe lane, labelled for what it is', () => {
    const wrapper = mount(EventModelView, { props: { descriptor: inferredHintModel() } })

    const card = wrapper.find('.em-slice[data-slice="WithdrawFunds"]').exists()
      ? wrapper.findAll('.em-card[data-kind="Hotspot"]').find((c) => c.attributes('data-hotspot-origin') === 'InferredHint')
      : undefined
    expect(card).toBeDefined()
    expect(card!.attributes('data-lane')).toBe('Wireframe')
    expect(card!.attributes('data-provenance')).toBe('Declared')
    expect(card!.find('.em-hotspot-origin').text()).toBe('Inferred')
    expect(card!.find('.em-hotspot-text').text()).toBe(INFERRED_AGAINST)
    // a hotspot like the others: not a question, not a disagreement
    expect(card!.attributes('data-question')).toBeUndefined()
    expect(card!.attributes('data-disagreement')).toBeUndefined()
  })

  it('gives the card a place like any other hotspot element', () => {
    const graph = layoutEventModel(inferredHintModel())
    const node = graph.nodes.find((n) => n.element.label === INFERRED_AGAINST)
    expect(node?.element.kind).toBe('Hotspot')
    expect(node?.sliceName).toBe('WithdrawFunds')
  })

  it('lays out and draws a model with no markers exactly as before', () => {
    // what the JasperFx release with jasperfx#1308 writes for a slice nobody marked: both members, empty
    const current = withdrawFundsModel()
    for (const slice of current.slices ?? []) {
      slice.inferredHints = []
      slice.inferredHintHotspots = []
    }
    expect(geometryOf(layoutEventModel(current))).toEqual(geometryOf(layoutEventModel(withdrawFundsModel())))

    const wrapper = mount(EventModelView, { props: { descriptor: current } })
    expect(wrapper.find('[data-hotspot-origin="InferredHint"]').exists()).toBe(false)
    expect(wrapper.findAll('.em-card').length).toBe(
      mount(EventModelView, { props: { descriptor: withdrawFundsModel() } }).findAll('.em-card').length
    )
  })
})
