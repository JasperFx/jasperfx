/// <reference types="vite/client" />
import { mount } from '@vue/test-utils'
import { describe, expect, it } from 'vitest'
import EventModelView from '../EventModelView.vue'
import source from '../EventModelView.vue?raw'
import {
  EVENT_MODEL_DARK_PALETTE,
  EVENT_MODEL_PALETTE,
  EVENT_MODEL_THEME_TOKENS,
  OUTLINED_KINDS,
  kindColorVar
} from '../palette'
import type { EventModelElementKind } from '../types'
import { enrolmentModel, fourSourceModel, linkedThreeSliceModel, twoAggregateModel, withdrawFundsModel } from './fixtures'

/**
 * A card is a tint of its kind's colour, edged and inked in the same hue, under a head line that names its kind.
 * The card hands the stylesheet its kind's `--em-kind-*` colour (jasperfx#1378), and `.em-card` mixes the fill,
 * the ink and the edge from it over `--em-card-ground` and `--em-card-text`, so a host or the dark palette that
 * recolours a kind recolours its tint too. happy-dom applies no stylesheet and mixes no colour, so the rules are
 * read as text and the mixes are computed here, as a browser computes `color-mix(in srgb, …)`.
 */
const cards = (descriptor = withdrawFundsModel()) => mount(EventModelView, { props: { descriptor } }).findAll('.em-card')
const card = (kind: string, descriptor = withdrawFundsModel()) => cards(descriptor).find((c) => c.attributes('data-kind') === kind)!

function rulesFor(selector: RegExp) {
  // From after the <style> tag, so the first rule's selector is not read with the tag in front of it.
  const style = source.slice(source.indexOf('>', source.indexOf('<style')) + 1).replace(/\/\*[\s\S]*?\*\//g, '')
  return [...style.matchAll(/([^{}]+)\{([^}]*)\}/g)]
    .map(([, s, body]) => ({ selector: s.trim(), body }))
    .filter((r) => r.selector.split(',').some((s: string) => selector.test(s.trim())))
}
const body = (selector: RegExp) => rulesFor(selector).map((r) => r.body).join(';')

const token = (name: string) => EVENT_MODEL_THEME_TOKENS.find((t) => t.name === name)!
const ground = `var(--em-card-ground, var(--_em-card-ground, ${token('--em-card-ground').light}))`
const text = `var(--em-card-text, var(--_em-card-text, ${token('--em-card-text').light}))`

describe('a card', () => {
  it('hands the stylesheet its kind’s colour, and an outlined kind a tint of none', () => {
    const command = card('Command').attributes('style')
    const handler = card('Handler').attributes('style')

    expect(command).toContain(`--_em-card-kind: ${kindColorVar('Command')}`)
    expect(command).not.toContain('--_em-card-tint')
    expect(handler).toContain(`--_em-card-kind: ${kindColorVar('Handler')}`)
    expect(handler).toContain('--_em-card-tint: 0%')
  })

  it('names its kind on its head line, and keeps its text to its label', () => {
    const command = card('Command')
    const readModel = card('ReadModel')

    expect(command.find('.em-card-head').attributes('data-caption')).toBe('Command')
    expect(readModel.find('.em-card-head').attributes('data-caption')).toBe('Read model')
    // Drawn from the attribute, so the card's text, which hosts and tests read, is still its label.
    expect(command.text()).toBe('WithdrawFunds')
  })

  it('gives a hotspot no kind name: its origin already says what it is', () => {
    const hotspot = cards(fourSourceModel()).find((c) => c.attributes('data-kind') === 'Hotspot')!

    expect(hotspot.find('.em-card-head').attributes('data-caption')).toBeUndefined()
  })

  it('edges a card in 1.25px, an outlined kind in 2px, and dashes a message', () => {
    expect(card('Command').attributes('style')).toContain('border-width: 1.25px')
    expect(card('Command').attributes('style')).toContain('border-style: solid')
    expect(card('Handler').attributes('style')).toContain('border-width: 2px')
    expect(card('Message', twoAggregateModel()).attributes('style')).toContain('border-style: dashed')
  })

  it('carries its origin, its actor and a disagreement on its head line, beside its kind', () => {
    const linked = cards(linkedThreeSliceModel()).find((c) => c.find('.em-origin').exists())!
    expect(linked.find('.em-card-head .em-origin').exists()).toBe(true)

    expect(cards(enrolmentModel()).some((c) => c.find('.em-card-head [data-testid="card-actor"]').exists())).toBe(true)
    expect(cards(fourSourceModel()).some((c) => c.find('.em-card-head [data-testid="card-disagreement"]').exists())).toBe(true)
  })
})

describe('the card stylesheet', () => {
  it('mixes the fill, ink and edge from the kind’s colour over the card ground and toward the card text', () => {
    const rule = body(/^\.em-card$/)

    expect(rule).toContain(`--_em-card-fill: color-mix(in srgb, var(--_em-card-kind) var(--_em-card-tint, 16%), ${ground})`)
    expect(rule).toContain(`--_em-card-ink: color-mix(in srgb, var(--_em-card-kind) 25%, ${text})`)
    expect(rule).toContain(`--_em-card-edge: color-mix(in srgb, var(--_em-card-kind) 75%, ${text})`)
    expect(rule).toMatch(/border-radius\s*:\s*10px/)
  })

  it('dots the kind name in the card’s edge colour', () => {
    expect(body(/^\.em-card-head::before$/)).toMatch(/content\s*:\s*attr\(data-caption\)/)
    expect(body(/^\.em-card-head::before$/)).toMatch(/var\(--_em-card-edge\)/)
  })

  it('outlines a selected card in the accent colour, a theme property', () => {
    expect(body(/^\.em-card\[data-selected='true'\]$/)).toMatch(
      /outline\s*:[^;]*var\(--em-accent, var\(--_em-accent, #4f46e5\)\)/
    )
  })

  it('drops the kind name at the compact level, and paints the card in its edge colour at overview', () => {
    // Only the name: the origin and the actor on the same line stay, as they did before it existed.
    expect(body(/\[data-lod='compact'\] \.em-card-head::before$/)).toMatch(/display\s*:\s*none/)
    expect(body(/\[data-lod='overview'\] \.em-card$/)).toMatch(/background\s*:\s*var\(--_em-card-edge\)/)
  })
})

// ------------------------------------------------------------------ the mixes, as a browser computes them

function rgb(hex: string): number[] {
  const digits = hex.replace('#', '')
  const full = digits.length === 3 ? [...digits].map((d) => d + d).join('') : digits
  return [0, 2, 4].map((i) => parseInt(full.slice(i, i + 2), 16))
}

/** `color-mix(in srgb, a p%, b)`: each channel `a·p + b·(1 − p)`. */
function mix(a: string, percent: number, b: string): number[] {
  const [x, y] = [rgb(a), rgb(b)]
  return x.map((channel, i) => channel * (percent / 100) + y[i] * (1 - percent / 100))
}

function luminance(channels: number[]): number {
  const [r, g, b] = channels.map((value) => {
    const c = value / 255
    return c <= 0.03928 ? c / 12.92 : ((c + 0.055) / 1.055) ** 2.4
  })
  return 0.2126 * r + 0.7152 * g + 0.0722 * b
}

function contrast(a: number[], b: number[]): number {
  const [high, low] = [luminance(a), luminance(b)].sort((x, y) => y - x)
  return (high + 0.05) / (low + 0.05)
}

describe('the tints stay readable (jasperfx#1378)', () => {
  const KINDS = Object.keys(EVENT_MODEL_PALETTE) as EventModelElementKind[]
  const schemes = [
    { name: 'light', palette: EVENT_MODEL_PALETTE, ground: token('--em-card-ground').light, text: token('--em-card-text').light },
    { name: 'dark', palette: EVENT_MODEL_DARK_PALETTE, ground: token('--em-card-ground').dark, text: token('--em-card-text').dark }
  ]

  it('inks every card at WCAG AA or better on its own fill, in both palettes', () => {
    for (const scheme of schemes) {
      for (const kind of KINDS) {
        const colour = scheme.palette[kind]
        const fill = mix(colour, OUTLINED_KINDS.includes(kind) ? 0 : 16, scheme.ground)
        const ink = mix(colour, 25, scheme.text)
        const ratio = contrast(ink, fill)
        expect(ratio, `${scheme.name} ${kind} ${ratio.toFixed(2)}`).toBeGreaterThanOrEqual(4.5)
      }
    }
  })

  it('draws every edge apart from the card ground, white kinds too', () => {
    for (const scheme of schemes) {
      for (const kind of KINDS) {
        const edge = mix(scheme.palette[kind], 75, scheme.text)
        const ratio = contrast(edge, rgb(scheme.ground))
        expect(ratio, `${scheme.name} ${kind} ${ratio.toFixed(2)}`).toBeGreaterThanOrEqual(1.5)
      }
    }
  })
})
