/// <reference types="vite/client" />
import { mount, type VueWrapper } from '@vue/test-utils'
import { describe, expect, it } from 'vitest'
import EventModelView from '../EventModelView.vue'
import source from '../EventModelView.vue?raw'
import { linkedThreeSliceModel, withdrawFundsModel } from './fixtures'

/**
 * The lines between cards. An edge inside a slice is a neutral grey; a link between slices takes its kind's colour
 * and a dash. Selecting a card lights its lines in the accent colour, thicker, and fades every other line, so the
 * reader sees what the card is wired to without the rest of the board going away.
 *
 * happy-dom applies no stylesheet, so the rules are read as text, as `cardLook.spec.ts` does.
 */
function rulesFor(selector: RegExp) {
  const style = source.slice(source.indexOf('>', source.indexOf('<style')) + 1).replace(/\/\*[\s\S]*?\*\//g, '')
  return [...style.matchAll(/([^{}]+)\{([^}]*)\}/g)]
    .map(([, s, body]) => ({ selector: s.trim(), body }))
    .filter((r) => r.selector.split(',').some((s: string) => selector.test(s.trim())))
}
const body = (selector: RegExp) => rulesFor(selector).map((r) => r.body).join(';')

const edge = (wrapper: VueWrapper, from: string, to: string) =>
  wrapper.findAll('.em-edge').find((e) => e.attributes('data-from') === from && e.attributes('data-to') === to)!

const clickCard = (wrapper: VueWrapper, kind: string, label: string) =>
  wrapper.findAll('.em-card').find((c) => c.attributes('data-kind') === kind && c.text().includes(label))!.trigger('click')

const COMMAND = 'WithdrawFunds/Command/Bank.WithdrawFunds'
const HANDLER = 'WithdrawFunds/Handler/Bank.AccountHandler'
const TRIGGER = 'WithdrawFunds/Trigger/Teller screen'
const EVENT = 'WithdrawFunds/Event/Bank.FundsWithdrawn'

describe('lines at rest', () => {
  it('neither lights nor fades a line while nothing is selected', () => {
    const wrapper = mount(EventModelView, { props: { descriptor: linkedThreeSliceModel() } })
    const lines = [...wrapper.findAll('.em-edge'), ...wrapper.findAll('.em-link')]

    expect(lines.some((l) => l.attributes('data-lit') || l.attributes('data-dimmed'))).toBe(false)
  })

  it('heads an edge with the neutral arrow, and a link with its kind’s arrow', () => {
    const plain = mount(EventModelView, { props: { descriptor: withdrawFundsModel() } })
    const linked = mount(EventModelView, { props: { descriptor: linkedThreeSliceModel() } })

    expect(edge(plain, COMMAND, HANDLER).attributes('marker-end')).toBe('url(#em-arrow)')
    expect(linked.findAll('.em-link').map((l) => l.attributes('marker-end'))).toEqual([
      'url(#em-arrow-EventTriggers)',
      'url(#em-arrow-EventTriggers)'
    ])
  })

  it('defines one arrowhead per link kind, one for an edge and one for a lit line', () => {
    const wrapper = mount(EventModelView, { props: { descriptor: linkedThreeSliceModel() } })
    const ids = wrapper.findAll('.em-edges marker').map((m) => m.attributes('id'))

    expect(ids).toEqual([
      'em-arrow',
      'em-arrow-lit',
      'em-arrow-EventTriggers',
      'em-arrow-MessageTriggers',
      'em-arrow-EventConsumed',
      'em-arrow-ReadModelRead'
    ])
  })
})

describe('a selected card’s lines', () => {
  it('lights the edges that touch the card and fades the others', async () => {
    const wrapper = mount(EventModelView, { props: { descriptor: withdrawFundsModel() } })
    await clickCard(wrapper, 'Command', 'WithdrawFunds')

    for (const lit of [edge(wrapper, TRIGGER, COMMAND), edge(wrapper, COMMAND, HANDLER)]) {
      expect(lit.attributes('data-lit')).toBe('true')
      expect(lit.attributes('data-dimmed')).toBeUndefined()
      expect(lit.attributes('marker-end')).toBe('url(#em-arrow-lit)')
    }
    const other = edge(wrapper, HANDLER, EVENT)
    expect(other.attributes('data-lit')).toBeUndefined()
    expect(other.attributes('data-dimmed')).toBe('true')
    expect(other.attributes('marker-end')).toBe('url(#em-arrow)')
  })

  it('lights a slice’s edges when the slice itself is selected', async () => {
    const wrapper = mount(EventModelView, { props: { descriptor: withdrawFundsModel() } })
    await wrapper.findAll('.em-slice-name').find((s) => s.text() === 'WithdrawFunds')!.trigger('click')

    const own = wrapper.findAll('.em-edge').filter((e) => e.attributes('data-from')!.startsWith('WithdrawFunds/'))
    const others = wrapper.findAll('.em-edge').filter((e) => !e.attributes('data-from')!.startsWith('WithdrawFunds/'))
    expect(own.length).toBeGreaterThan(0)
    expect(own.every((e) => e.attributes('data-lit') === 'true')).toBe(true)
    expect(others.length).toBeGreaterThan(0)
    expect(others.every((e) => e.attributes('data-dimmed') === 'true')).toBe(true)
  })

  it('lights the links of the card’s slice with the lit arrow and fades the other links', async () => {
    const wrapper = mount(EventModelView, { props: { descriptor: linkedThreeSliceModel() } })
    await clickCard(wrapper, 'ReadModel', 'Balance')

    const lit = wrapper.find('.em-link[data-lit]')
    const faded = wrapper.findAll('.em-link[data-dimmed]')
    expect(lit.attributes('data-to-slice')).toBe('AccountBalance')
    expect(lit.attributes('marker-end')).toBe('url(#em-arrow-lit)')
    expect(faded).toHaveLength(1)
    expect(faded[0]!.attributes('data-to-slice')).toBe('SendWelcome')
    expect(faded[0]!.attributes('marker-end')).toBe('url(#em-arrow-EventTriggers)')
  })
})

describe('the line stylesheet', () => {
  it('draws an edge in the neutral arrow colour at 1.9px, thick enough to read at rest', () => {
    const rule = body(/^\.em-edge$/)

    expect(rule).toMatch(/stroke:\s*var\(--em-edge, var\(--_em-edge, #8c919a\)\)/)
    expect(rule).toMatch(/stroke-width:\s*1\.9\b/)
    expect(body(/^\.em-arrow-head$/)).toMatch(/fill:\s*var\(--em-edge, var\(--_em-edge, #8c919a\)\)/)
  })

  it('draws a link dashed, at 2px, in its kind’s colour', () => {
    const rule = body(/^\.em-link$/)
    expect(rule).toMatch(/stroke-width:\s*2;/)
    expect(rule).toMatch(/stroke-dasharray:\s*6 5/)
    expect(rule).toMatch(/opacity:\s*0?\.85/)

    const colours: Record<string, string> = {
      EventTriggers: 'var(--em-link-event-triggers, var(--_em-link-event-triggers, #d97706))',
      MessageTriggers: 'var(--em-link-message-triggers, var(--_em-link-message-triggers, #7b5be4))',
      EventConsumed: 'var(--em-link-event-consumed, var(--_em-link-event-consumed, #f29d0c))',
      ReadModelRead: 'var(--em-link-read-model-read, var(--_em-link-read-model-read, #2f9e5b))'
    }
    for (const [kind, colour] of Object.entries(colours)) {
      const kindRule = body(new RegExp(`\\[data-kind='${kind}'\\]$`))
      expect(kindRule, kind).toContain(`--_em-line: ${colour}`)
    }
    expect(body(/^\.em-link$/)).toMatch(/stroke:\s*var\(--_em-line, var\(--em-edge, /)
    expect(body(/^\.em-arrow-head\[data-kind\]$/)).toMatch(/fill:\s*var\(--_em-line, var\(--em-edge, /)
  })

  it('keeps a glyph per kind beside the colour, for a reader who cannot tell amber from orange', () => {
    expect(body(/^\.em-link\[data-kind='EventConsumed'\]$/)).toMatch(/stroke-dasharray:/)
    expect(body(/^\.em-link\[data-kind='ReadModelRead'\]$/)).toMatch(/stroke-dasharray:/)
  })

  it('lights a line in the accent colour at 2.6px, its head too, and fades the rest to .18', () => {
    const lit = body(/^\.em-(edge|link)\[data-lit\]$/)
    expect(lit).toMatch(/stroke:\s*var\(--em-accent, var\(--_em-accent, #4f46e5\)\)/)
    expect(lit).toMatch(/stroke-width:\s*2\.6\b/)
    expect(lit).toMatch(/opacity:\s*1\b/)
    expect(body(/^\.em-arrow-head\[data-lit\]$/)).toMatch(/fill:\s*var\(--em-accent, var\(--_em-accent, #4f46e5\)\)/)
    expect(body(/^\.em-(edge|link)\[data-dimmed\]$/)).toMatch(/opacity:\s*0?\.18/)
  })
})
