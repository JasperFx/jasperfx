/// <reference types="vite/client" />
import { describe, expect, it } from 'vitest'
import source from '../EventModelView.vue?raw'

/**
 * The filter bar's look, which happy-dom cannot check: it applies no stylesheet, so this reads the rules
 * themselves, as `chapterBandOpacity.spec.ts` does.
 */
function rulesFor(selector: RegExp) {
  // Comments go first: one above a rule would otherwise read as part of its selector.
  const style = source.slice(source.indexOf('<style')).replace(/\/\*[\s\S]*?\*\//g, '')
  return [...style.matchAll(/([^{}]+)\{([^}]*)\}/g)]
    .map(([, s, body]) => ({ selector: s.trim(), body }))
    .filter((r) => r.selector.split(',').some((s: string) => selector.test(s.trim())))
}

/**
 * An active filter chip was filled with `currentColor` while its text stayed `currentColor` too, so its name
 * vanished into its own fill: a white pill on a dark host, a black one on a light host. The canvas does not know
 * the host's background, so the chip cannot invert; it washes its fill instead.
 */
describe('an active filter chip', () => {
  const active = rulesFor(/\.em-filter-chip\[data-on='true'\]\s*$/)

  it('is styled', () => {
    expect(active.length).toBeGreaterThan(0)
  })

  it('never fills itself with the colour its text is drawn in', () => {
    for (const rule of active) expect(rule.body, rule.selector).not.toMatch(/background(-color)?\s*:\s*currentColor\s*(;|$)/i)
  })

  it('draws at full strength, so it stands out from the faded chips that are off', () => {
    expect(active.map((r) => r.body).join(';')).toMatch(/(^|[;\s])opacity\s*:\s*1\s*(;|$)/)
  })

  it('keeps its width when it turns on, so the chips after it do not jump', () => {
    for (const rule of active) {
      expect(rule.body, rule.selector).not.toMatch(/(^|[;\s])(border(-width)?|padding|font-weight)\s*:/)
    }
  })
})

/** Each kind of chip is a labelled row of its own, so a group never starts halfway along another's line. */
describe('the filter bar', () => {
  const body = (selector: RegExp) => rulesFor(selector).map((r) => r.body).join(';')

  it('lines its labels up in a column, each group on a row of its own', () => {
    const bar = body(/^\.em-filterbar$/)
    expect(bar).toMatch(/display\s*:\s*grid/)
    expect(bar).toMatch(/grid-template-columns\s*:\s*max-content\b/)
  })

  it('spans the search row across both columns', () => {
    expect(body(/^\.em-filter-top$/)).toMatch(/grid-column\s*:\s*1\s*\/\s*-1/)
  })
})
