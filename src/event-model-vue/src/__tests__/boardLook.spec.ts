/// <reference types="vite/client" />
import { mount } from '@vue/test-utils'
import { describe, expect, it } from 'vitest'
import EventModelView from '../EventModelView.vue'
import source from '../EventModelView.vue?raw'
import { withdrawFundsModel } from './fixtures'

/**
 * The board around the cards: a faint tint per lane, chapter names in the accent colour, slice names that read at
 * full strength, and the pattern as a pill. happy-dom applies no stylesheet, so the rules are read as text, as
 * `cardLook.spec.ts` does.
 */
function rulesFor(selector: RegExp) {
  const style = source.slice(source.indexOf('>', source.indexOf('<style')) + 1).replace(/\/\*[\s\S]*?\*\//g, '')
  return [...style.matchAll(/([^{}]+)\{([^}]*)\}/g)]
    .map(([, s, body]) => ({ selector: s.trim(), body }))
    .filter((r) => r.selector.split(',').some((s: string) => selector.test(s.trim())))
}
const body = (selector: RegExp) => rulesFor(selector).map((r) => r.body).join(';')

describe('a lane', () => {
  it('names its lane, so the stylesheet can tint it', () => {
    const wrapper = mount(EventModelView, { props: { descriptor: withdrawFundsModel() } })

    expect(wrapper.findAll('.em-lane-band').map((b) => b.attributes('data-lane'))).toEqual([
      'Wireframe',
      'Command',
      'EventStream',
      'ReadModel'
    ])
  })

  it('takes a faint tint of what it holds: commands and read models blue, events amber, the wireframe grey', () => {
    const tints: Record<string, string> = {
      Wireframe: 'var(--em-lane-wireframe, var(--_em-lane-wireframe, rgba(120, 113, 108, 0.035)))',
      Command: 'var(--em-lane-command, var(--_em-lane-command, rgba(59, 130, 246, 0.03)))',
      ReadModel: 'var(--em-lane-command, var(--_em-lane-command, rgba(59, 130, 246, 0.03)))',
      EventStream: 'var(--em-lane-event, var(--_em-lane-event, rgba(245, 159, 0, 0.045)))'
    }
    for (const [lane, tint] of Object.entries(tints)) {
      expect(body(new RegExp(`^\\.em-lane-band\\[data-lane='${lane}'\\]$`)), lane).toContain(`--_em-lane-tint: ${tint}`)
    }
    expect(body(/^\.em-lane-band$/)).toMatch(/background:\s*var\(--_em-lane-tint/)
    expect(body(/^\.em-lane-band\[data-empty\]$/)).toMatch(/--_em-lane-tint:\s*transparent/)
  })

  it('leaves an empty lane untinted, its rule after the lanes’ own so it wins over them', () => {
    // The same specificity as `[data-lane='…']`, so only coming later in the stylesheet makes it win.
    const clear = source.lastIndexOf('--_em-lane-tint: transparent')
    for (const lane of ['Wireframe', 'Command', 'ReadModel', 'EventStream']) {
      expect(clear, lane).toBeGreaterThan(source.indexOf(`.em-lane-band[data-lane='${lane}']`))
    }
  })

  it('fades its rule, never itself, so its tint is not faded twice', () => {
    const rules = rulesFor(/^\.em-lane-band(\[[^\]]*\])*$/)

    expect(rules.length).toBeGreaterThan(0)
    for (const rule of rules) expect(rule.body, rule.selector).not.toMatch(/(^|[;\s])opacity\s*:/)
    expect(body(/^\.em-lane-band$/)).toMatch(/border-top:\s*1px solid color-mix\(in srgb, currentColor 12%, transparent\)/)
  })
})

describe('a chapter band', () => {
  it('is a wash of the accent colour, stronger under the pointer', () => {
    expect(body(/^\.em-chapter-band$/)).toMatch(/background:\s*color-mix\(in srgb, var\(--em-accent, var\(--_em-accent, #4f46e5\)\) 1\d%, transparent\)/)
    expect(body(/^\.em-chapter-band:hover$/)).toMatch(/background:\s*color-mix\(in srgb, var\(--em-accent, var\(--_em-accent, #4f46e5\)\) 2\d%, transparent\)/)
  })

  it('names its chapter in small capitals, in the accent colour', () => {
    const name = body(/^\.em-chapter-name$/)

    expect(name).toMatch(/color:\s*var\(--em-accent, var\(--_em-accent, #4f46e5\)\)/)
    expect(name).toMatch(/text-transform:\s*uppercase/)
    expect(name).toMatch(/letter-spacing:\s*0?\.06em/)
    expect(body(/^\.em-chapter-band$/)).toMatch(/font-size:\s*11px/)
    expect(body(/^\.em-chapter-band$/)).toMatch(/font-weight:\s*650/)
  })
})

describe('a slice column', () => {
  it('fades its rule, never its header, so the slice name reads at full strength', () => {
    // Dimming a whole column outside the focus is the one place opacity on the column is meant.
    const rules = rulesFor(/^\.em-slice(\[[^\]]*\])*$/).filter((r) => !/\[data-dimmed='true'\]/.test(r.selector))

    expect(rules.length).toBeGreaterThan(0)
    for (const rule of rules) expect(rule.body, rule.selector).not.toMatch(/(^|[;\s])opacity\s*:/)
    expect(body(/^\.em-slice$/)).toMatch(/border-left:\s*1px dashed color-mix\(in srgb, currentColor 45%, transparent\)/)
  })

  it('names its slice at 15px, and in the accent colour under the pointer or when selected', () => {
    const name = body(/^\.em-slice-name$/)

    expect(name).toMatch(/font-size:\s*15px/)
    expect(name).toMatch(/font-weight:\s*650/)
    expect(body(/^\.em-slice-name:hover$/)).toMatch(/color:\s*var\(--em-accent, var\(--_em-accent, #4f46e5\)\)/)
    expect(body(/^\.em-slice\[data-selected='true'\] \.em-slice-name$/)).toMatch(/color:\s*var\(--em-accent, var\(--_em-accent, #4f46e5\)\)/)
  })

  it('judges the room for its name at the size the stylesheet draws it', () => {
    // jasperfx#1334 estimates whether a column holds a few letters of the name; a stale size there would let a
    // name the column cannot hold run into the next one.
    const sizes = source.match(/const SLICE_NAME_FONT_SIZE = \{ detail: (\d+), compact: (\d+), overview: (\d+) \}/)
    const drawn = body(/^\.em-slice-name$/).match(/font-size:\s*(\d+)px/)

    expect(sizes).not.toBeNull()
    expect(drawn).not.toBeNull()
    expect(sizes![1]).toBe(drawn![1])
    expect(sizes![2]).toBe(drawn![1])
  })

  it('draws its pattern as a pill on the surface colour, where the pattern shows', () => {
    const pill = body(/^\.em-slice-pattern$/)

    expect(pill).toMatch(/border:\s*1px solid var\(--em-pill-edge, var\(--_em-pill-edge, #d5d1c7\)\)/)
    expect(pill).toMatch(/border-radius:\s*999px/)
    expect(pill).toMatch(/background:\s*var\(--em-pill, var\(--_em-pill, #ffffff\)\)/)
    expect(pill).toMatch(/color:\s*var\(--em-pill-ink, var\(--_em-pill-ink, #61666f\)\)/)
    expect(pill).toMatch(/font-size:\s*11px/)
    // Still only at overview and on a Query slice: the header has no room for it beside a name at detail.
    expect(pill).toMatch(/display:\s*none/)
  })
})
