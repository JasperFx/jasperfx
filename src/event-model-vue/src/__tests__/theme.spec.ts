/// <reference types="vite/client" />
import { mount } from '@vue/test-utils'
import { describe, expect, it } from 'vitest'
import EventModelView from '../EventModelView.vue'
import viewSource from '../EventModelView.vue?raw'
import minimapSource from '../EventModelMinimap.vue?raw'
import {
  DASHED_KINDS,
  EVENT_MODEL_DARK_PALETTE,
  EVENT_MODEL_PALETTE,
  EVENT_MODEL_THEME_TOKENS,
  OUTLINED_KINDS,
  UNKNOWN_KIND_COLOR,
  UNKNOWN_KIND_DARK_COLOR,
  colorFor,
  darkInkFor,
  inkFor,
  kindColorVar,
  kindInkVar,
  kindToken
} from '../palette'
import type { EventModelElementKind } from '../types'
import { largeModel, withdrawFundsModel } from './fixtures'

/**
 * jasperfx#1378 — the canvas takes its colours from CSS custom properties, with the light palette as
 * the default and a dark palette a host switches on.
 *
 * happy-dom applies no stylesheet and computes no `var()`, so these tests read the wiring itself: the
 * declarations in the component's `<style>` blocks, the custom properties on the cards, and a small
 * resolver that follows a `var()` chain the way a browser does. That is enough to pin what a browser
 * draws for a light host (nothing set), a dark host (the dark block's properties set), and a host that
 * sets its own `--em-*`.
 */

const KINDS = Object.keys(EVENT_MODEL_PALETTE) as EventModelElementKind[]

// ------------------------------------------------------------------ reading the stylesheets

function stripComments(css: string): string {
  return css.replace(/\/\*[\s\S]*?\*\//g, '')
}

function styleBlock(source: string, opening: string): string {
  const start = source.indexOf(opening)
  expect(start, `${opening} block`).toBeGreaterThanOrEqual(0)
  const end = source.indexOf('</style>', start)
  return stripComments(source.slice(start + opening.length, end))
}

const scoped = styleBlock(viewSource, '<style scoped>')
const unscoped = styleBlock(viewSource, '<style>\n')

/**
 * The declarations of every rule whose selector contains `selector`, in source order. A selector
 * ending in ` {` must match the rule's selector exactly.
 */
function declarationsOf(css: string, selector: string): Map<string, string>[] {
  const out: Map<string, string>[] = []
  for (const match of css.matchAll(/([^{}]+)\{([^{}]*)\}/g)) {
    const exact = selector.endsWith(' {')
    if (exact ? match[1].trim() !== selector.slice(0, -2) : !match[1].includes(selector)) continue
    const declarations = new Map<string, string>()
    for (const line of match[2].split(';')) {
      const colon = line.indexOf(':')
      if (colon < 0) continue
      declarations.set(line.slice(0, colon).trim(), line.slice(colon + 1).trim())
    }
    out.push(declarations)
  }
  return out
}

const darkBlocks = declarationsOf(unscoped, '.em-canvas')
  .filter((block) => block.get('color-scheme') === 'dark')

/** The custom properties the dark palette sets, as a browser would see them on the canvas. */
const darkProperties = darkBlocks[0]

// ------------------------------------------------------------------ resolving a var() chain

/**
 * Resolves `var(--a, var(--b, #fff))` against a set of defined custom properties, the way a browser
 * does: the first property that is defined wins, else the fallback, recursively.
 */
function resolve(value: string, defined: ReadonlyMap<string, string>): string {
  const match = /^var\(\s*(--[\w-]+)\s*(?:,\s*([\s\S]*))?\)$/.exec(value.trim())
  if (!match) return value.trim()
  const own = defined.get(match[1])
  if (own !== undefined) return resolve(own, defined)
  return match[2] === undefined ? '' : resolve(match[2], defined)
}

const LIGHT_HOST = new Map<string, string>()

// ------------------------------------------------------------------ contrast

function luminance(hex: string): number {
  const digits = hex.replace('#', '')
  const full = digits.length === 3 ? [...digits].map((d) => d + d).join('') : digits
  const [r, g, b] = [0, 2, 4].map((i) => {
    const c = parseInt(full.slice(i, i + 2), 16) / 255
    return c <= 0.03928 ? c / 12.92 : ((c + 0.055) / 1.055) ** 2.4
  })
  return 0.2126 * r + 0.7152 * g + 0.0722 * b
}

function contrast(a: string, b: string): number {
  const [high, low] = [luminance(a), luminance(b)].sort((x, y) => y - x)
  return (high + 0.05) / (low + 0.05)
}

/** The grounds a dark host puts the canvas on: GitHub's, VS Code's, Element Plus's. */
const DARK_GROUNDS = ['#0d1117', '#1e1e1e', '#141414']

// ================================================================== tests

describe('kind tokens (jasperfx#1378)', () => {
  it('names each kind in kebab case, and an unknown kind as unknown', () => {
    expect(kindToken('Command')).toBe('command')
    expect(kindToken('ReadModel')).toBe('read-model')
    expect(kindToken('ExternalSystem')).toBe('external-system')
    expect(kindToken('Speculative' as never)).toBe('unknown')
  })

  it('reads the host property first, then the palette layer, then the light hex', () => {
    expect(kindColorVar('Event')).toBe('var(--em-kind-event, var(--_em-kind-event, #F5A623))')
    expect(kindInkVar('Aggregate')).toBe(
      'var(--em-kind-aggregate-ink, var(--_em-kind-aggregate-ink, #1F2933))'
    )
    expect(kindColorVar('Speculative' as never)).toBe(
      `var(--em-kind-unknown, var(--_em-kind-unknown, ${UNKNOWN_KIND_COLOR}))`
    )
  })

  it('resolves to the light palette, unchanged, for a host that sets nothing', () => {
    for (const kind of KINDS) {
      expect(resolve(kindColorVar(kind), LIGHT_HOST), kind).toBe(colorFor(kind))
      expect(resolve(kindInkVar(kind), LIGHT_HOST), kind).toBe(inkFor(kind))
    }
  })

  it('resolves to the dark palette where the dark block applies', () => {
    for (const kind of KINDS) {
      expect(resolve(kindColorVar(kind), darkProperties), kind).toBe(EVENT_MODEL_DARK_PALETTE[kind])
      expect(resolve(kindInkVar(kind), darkProperties), kind).toBe(darkInkFor(kind))
    }
    expect(resolve(kindColorVar('Speculative' as never), darkProperties)).toBe(UNKNOWN_KIND_DARK_COLOR)
  })

  it("lets a host's own --em-* win in both palettes", () => {
    const host = new Map([['--em-kind-event', '#123456']])
    expect(resolve(kindColorVar('Event'), host)).toBe('#123456')
    expect(resolve(kindColorVar('Event'), new Map([...darkProperties, ...host]))).toBe('#123456')
  })
})

describe('the component wires the tokens (jasperfx#1378)', () => {
  it('puts the kind token on the card as a custom property, the tint the stylesheet mixes from', () => {
    const wrapper = mount(EventModelView, { props: { descriptor: withdrawFundsModel() } })
    const cards = wrapper.findAll('.em-card')
    expect(cards.length).toBeGreaterThan(0)
    for (const card of cards) {
      const kind = card.attributes('data-kind') as EventModelElementKind
      const style = card.attributes('style')!
      const outlined = OUTLINED_KINDS.includes(kind)
      // A card is a tint of its kind's colour: `.em-card` mixes `--_em-card-fill`, `-ink` and `-edge` from it,
      // and an outlined kind takes a tint of none, the plain card ground.
      expect(style, kind).toContain(`--_em-card-kind: ${kindColorVar(kind)}`)
      if (outlined) expect(style, kind).toContain('--_em-card-tint: 0%')
      else expect(style, kind).not.toContain('--_em-card-tint')
      expect(style, kind).toContain(`border-style: ${DASHED_KINDS.includes(kind) ? 'dashed' : 'solid'}`)
      // No colour literal reaches the card except as the last fallback of its token.
      expect(style.replace(/var\([^;]*\)\)/g, ''), kind).not.toMatch(/#[0-9a-f]{3,8}\b/i)
    }
  })

  it('paints the card from those properties', () => {
    const [card] = declarationsOf(scoped, '.em-card {')
    expect(card.get('background')).toBe('var(--_em-card-fill)')
    expect(card.get('color')).toBe('var(--_em-card-ink)')
    expect(card.get('border-color')).toBe('var(--_em-card-edge)')
  })

  it('colours the minimap rects through the same tokens', () => {
    const wrapper = mount(EventModelView, { props: { descriptor: largeModel(12) }, attachTo: document.body })
    const nodes = wrapper.findAll('.em-minimap-node')
    expect(nodes.length).toBeGreaterThan(0)
    expect(nodes[0].attributes('fill')).toBeUndefined()
    expect(nodes[0].attributes('style')).toMatch(/^fill: var\(--em-kind-[\w-]+, var\(--_em-kind-[\w-]+, #[0-9A-F]{6}\)\);$/)
    wrapper.unmount()
  })

  it('leaves the canvas without a theme attribute unless the host passes one', () => {
    const light = mount(EventModelView, { props: { descriptor: withdrawFundsModel() } })
    expect(light.find('[data-testid="event-model"]').attributes('data-em-theme')).toBeUndefined()

    for (const theme of ['light', 'dark', 'auto'] as const) {
      const wrapper = mount(EventModelView, { props: { descriptor: withdrawFundsModel(), theme } })
      expect(wrapper.find('[data-testid="event-model"]').attributes('data-em-theme')).toBe(theme)
    }
  })

  it('leaves the background and ink to the host unless it sets --em-canvas-bg or --em-ink', () => {
    const [canvas] = declarationsOf(scoped, '.em-canvas {')
    expect(canvas.get('background')).toBe('var(--em-canvas-bg, transparent)')
    // No fallback: unset, the declaration is invalid at computed-value time and `color` inherits.
    expect(canvas.get('color')).toBe('var(--em-ink)')
  })
})

describe('the stylesheet carries no hard-coded colour (jasperfx#1378)', () => {
  const tokenUse = /var\((--em-[\w-]+), var\((--_em-[\w-]+), ([^()]+(?:\([^()]*\))?)\)\)/g

  it('writes every colour as var(--em-x, var(--_em-x, <light value>))', () => {
    for (const [name, css] of [['EventModelView', scoped], ['EventModelMinimap', styleBlock(minimapSource, '<style scoped>')]]) {
      const bare = css.replace(tokenUse, '')
      expect(bare, name).not.toMatch(/#[0-9a-f]{3,8}\b/i)
      expect(bare, name).not.toMatch(/\b(rgba?|hsla?)\(/)
      expect(bare, name).not.toMatch(/:\s*(white|black)\s*[;!]/)
    }
  })

  it('uses each documented token, with its documented light value as the fallback', () => {
    const uses = [...scoped.matchAll(tokenUse)]
    const byName = new Map(EVENT_MODEL_THEME_TOKENS.map((token) => [token.name, token]))
    for (const [, name, layer, fallback] of uses) {
      expect(byName.has(name), `${name} is in EVENT_MODEL_THEME_TOKENS`).toBe(true)
      expect(layer).toBe(name.replace('--em-', '--_em-'))
      expect(fallback.trim(), name).toBe(byName.get(name)!.light)
    }
    const used = new Set(uses.map((use) => use[1]))
    for (const token of EVENT_MODEL_THEME_TOKENS) expect(used.has(token.name), token.name).toBe(true)
  })
})

describe('the dark palette (jasperfx#1378)', () => {
  it('switches on from a host class or attribute, the theme prop, or the operating system', () => {
    expect(unscoped).toContain(":is(.dark, [data-theme='dark']) .em-canvas:not([data-em-theme])")
    expect(unscoped).toContain(".em-canvas[data-em-theme='dark']")
    expect(unscoped).toMatch(
      /@media \(prefers-color-scheme: dark\) \{\s*\.em-canvas\[data-em-theme='auto'\]/
    )
  })

  it('is one block, written once for the selectors and once for the media query', () => {
    expect(darkBlocks).toHaveLength(2)
    expect([...darkBlocks[1]]).toEqual([...darkBlocks[0]])
  })

  it('sets only the private layer, so a host property always wins', () => {
    for (const property of darkProperties.keys()) {
      if (property === 'color-scheme') continue
      expect(property).toMatch(/^--_em-/)
    }
  })

  it('carries every kind, every ink and every token at the values palette.ts exports', () => {
    const expected = new Map<string, string>([['color-scheme', 'dark']])
    for (const kind of KINDS) {
      expected.set(`--_em-kind-${kindToken(kind)}`, EVENT_MODEL_DARK_PALETTE[kind])
      expected.set(`--_em-kind-${kindToken(kind)}-ink`, darkInkFor(kind))
    }
    expected.set('--_em-kind-unknown', UNKNOWN_KIND_DARK_COLOR)
    expected.set('--_em-kind-unknown-ink', darkInkFor('Speculative' as never))
    for (const token of EVENT_MODEL_THEME_TOKENS) {
      expected.set(token.name.replace('--em-', '--_em-'), token.dark)
    }
    expect(Object.fromEntries(darkProperties)).toEqual(Object.fromEntries(expected))
  })

  it('pins a light island to the light palette', () => {
    const [light] = declarationsOf(unscoped, ".em-canvas[data-em-theme='light']")
    expect(light.get('color-scheme')).toBe('light')
    expect([...light.keys()].some((property) => property.startsWith('--'))).toBe(false)
  })
})

describe('the palettes stay readable and distinct (jasperfx#1378)', () => {
  it('writes every dark sticky in ink at WCAG AA or better', () => {
    for (const kind of KINDS) {
      if (OUTLINED_KINDS.includes(kind)) continue
      const ratio = contrast(EVENT_MODEL_DARK_PALETTE[kind], darkInkFor(kind))
      expect(ratio, `${kind} ${ratio.toFixed(2)}`).toBeGreaterThanOrEqual(4.5)
    }
    expect(contrast(UNKNOWN_KIND_DARK_COLOR, darkInkFor('Speculative' as never))).toBeGreaterThanOrEqual(4.5)
  })

  it('keeps an outlined kind, whose colour is its text, legible on a dark ground', () => {
    for (const kind of OUTLINED_KINDS) {
      for (const ground of DARK_GROUNDS) {
        const ratio = contrast(EVENT_MODEL_DARK_PALETTE[kind], ground)
        expect(ratio, `${kind} on ${ground}: ${ratio.toFixed(2)}`).toBeGreaterThanOrEqual(4.5)
      }
    }
  })

  it('keeps the verdict and finding colours legible on a dark ground', () => {
    for (const name of ['--em-status-passed', '--em-status-failed', '--em-status-drift', '--em-finding']) {
      const token = EVENT_MODEL_THEME_TOKENS.find((t) => t.name === name)!
      for (const ground of DARK_GROUNDS) {
        expect(contrast(token.dark, ground), `${name} on ${ground}`).toBeGreaterThanOrEqual(4.5)
      }
    }
  })

  it('groups the kinds by colour exactly as the light palette does', () => {
    // Command, handler and message share a colour in both; so do projection and read model, and
    // trigger and screen. Everything else is its own colour in both.
    const groups = (palette: Record<EventModelElementKind, string>) =>
      KINDS.map((a) => KINDS.filter((b) => palette[a].toLowerCase() === palette[b].toLowerCase()).join(','))
    expect(groups(EVENT_MODEL_DARK_PALETTE)).toEqual(groups(EVENT_MODEL_PALETTE))
  })

  it('keeps every pair of different dark kind colours well apart', () => {
    const rgb = (hex: string) => [1, 3, 5].map((i) => parseInt(hex.slice(i, i + 2), 16))
    const colours = [...new Set(Object.values(EVENT_MODEL_DARK_PALETTE))]
    for (const a of colours) {
      for (const b of colours) {
        if (a === b) continue
        const [x, y] = [rgb(a), rgb(b)]
        const distance = Math.hypot(x[0] - y[0], x[1] - y[1], x[2] - y[2])
        expect(distance, `${a} vs ${b}`).toBeGreaterThan(60)
      }
    }
  })
})
