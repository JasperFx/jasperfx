import { mount } from '@vue/test-utils'
import { describe, expect, it } from 'vitest'
import EventModelView from '../EventModelView.vue'
import { EMPTY_LANE_HEIGHT } from '../layout'
import { hasRoomForName } from '../text'
import type { EventModelDescriptor } from '../types'
import { chapteredModel, twoAggregateModel, withdrawFundsModel } from './fixtures'

// jasperfx#1333 — a lane with nothing on it is a thin line that keeps its caption.
describe('empty lanes in the view', () => {
  it('marks the empty lane, keeps its caption, and draws it at the thin height', () => {
    const wrapper = mount(EventModelView, { props: { descriptor: chapteredModel() } })
    const label = wrapper.find('.em-lane-label[data-lane="Wireframe"]')
    expect(label.attributes('data-empty')).toBe('true')
    expect(label.text()).toBe('Wireframe / Trigger')
    expect(label.attributes('style')).toContain(`height: ${EMPTY_LANE_HEIGHT}px`)
    expect(wrapper.find('.em-lane-band[data-lane="Wireframe"]').attributes('data-empty')).toBe('true')

    const command = wrapper.find('.em-lane-label[data-lane="Command"]')
    expect(command.attributes('data-empty')).toBeUndefined()
    expect(command.attributes('style')).toContain('height: 120px')
  })

  it('leaves every lane of a model with something in each unmarked', () => {
    const wrapper = mount(EventModelView, { props: { descriptor: withdrawFundsModel() } })
    expect(wrapper.findAll('.em-lane-label[data-empty]')).toHaveLength(0)
  })

  it('marks an empty stream row and keeps its caption', () => {
    // SettleTransfer names both aggregates, so with it alone drawn the lane still splits in two; with
    // the apply lists gone both its events fall back to its first aggregate, and Wallet has nothing.
    const model = twoAggregateModel()
    for (const aggregate of model.aggregates ?? []) aggregate.appliedEvents = []
    const wrapper = mount(EventModelView, {
      props: { descriptor: model, collapsedSlices: new Set(['TopUpWallet', 'WithdrawFunds', 'AccountBalance']) }
    })
    const rows = wrapper.findAll('.em-stream-row-label')
    expect(rows.map((r) => [r.text(), r.attributes('data-empty') ?? null])).toEqual([
      ['Account', null],
      ['Wallet', 'true']
    ])
    expect(rows[1].attributes('style')).toContain(`height: ${EMPTY_LANE_HEIGHT}px`)
  })
})

// jasperfx#1334 — a slice's name is cut to its column, and left out when even a few letters will not fit.
describe('slice names in narrow columns', () => {
  function model(names: string[]): EventModelDescriptor {
    return {
      name: 'Names',
      slices: names.map((name) => ({
        name,
        pattern: 'Command',
        elements: [{ id: `${name}/c`, kind: 'Command', lane: 'Command', label: 'Go' }],
        edges: []
      }))
    } as EventModelDescriptor
  }
  const header = (wrapper: ReturnType<typeof mount>, slice: string) =>
    wrapper.find(`.em-slice[data-slice="${slice}"] .em-slice-name`)

  it('draws a name that has room, with the full name on the hover', () => {
    const wrapper = mount(EventModelView, { props: { descriptor: model(['RecordGitHubObservation']) } })
    const name = header(wrapper, 'RecordGitHubObservation')
    expect(name.text()).toBe('RecordGitHubObservation')
    expect(name.attributes('title')).toBe('RecordGitHubObservation')
    expect(name.attributes('data-elided')).toBeUndefined()
  })

  it('leaves the name out of a column too narrow for a few letters, and keeps it on the hover', () => {
    const wrapper = mount(EventModelView, {
      props: {
        descriptor: model(['RecordGitHubObservation', 'ObservedNuGet']),
        collapsedSlices: new Set(['ObservedNuGet'])
      }
    })
    const name = header(wrapper, 'ObservedNuGet')
    expect(name.attributes('data-elided')).toBe('true')
    expect(name.text()).toBe('')
    expect(name.attributes('title')).toBe('ObservedNuGet')
    expect(name.attributes('aria-label')).toBe('ObservedNuGet')
    expect(wrapper.find('.em-slice[data-slice="ObservedNuGet"] .em-slice-header').attributes('data-name-elided')).toBe('true')

    // The expanded neighbour is untouched.
    expect(header(wrapper, 'RecordGitHubObservation').text()).toBe('RecordGitHubObservation')
  })

  it('judges the room at overview, where the name is counter-scaled to 40px', async () => {
    // A 180px column has room for a few letters at 40px; a collapsed one does not.
    const wrapper = mount(EventModelView, {
      props: {
        descriptor: model(['RecordGitHubObservation', 'ObservedNuGet']),
        collapsedSlices: new Set(['ObservedNuGet']),
        initialViewport: { zoom: 0.25 }
      }
    })
    await wrapper.vm.$nextTick()
    await wrapper.vm.$nextTick()
    expect(wrapper.find('.em-viewport').attributes('data-lod')).toBe('overview')
    expect(header(wrapper, 'RecordGitHubObservation').attributes('data-elided')).toBeUndefined()
    expect(header(wrapper, 'ObservedNuGet').attributes('data-elided')).toBe('true')
  })
})

describe('hasRoomForName', () => {
  it('needs room for three letters and an ellipsis, or the whole of a shorter name', () => {
    expect(hasRoomForName('RecordGitHubObservation', 200, 11)).toBe(true)
    expect(hasRoomForName('RecordGitHubObservation', 10, 11)).toBe(false)
    expect(hasRoomForName('RecordGitHubObservation', 40, 40)).toBe(false)
    expect(hasRoomForName('Go', 20, 11)).toBe(true)
    expect(hasRoomForName('', 500, 11)).toBe(false)
  })
})
