/// <reference types="vite/client" />
import { mount, type VueWrapper } from '@vue/test-utils'
import { describe, expect, it } from 'vitest'
import EventModelView from '../EventModelView.vue'
import source from '../EventModelView.vue?raw'
import { examplesModel, labelledModel, rulesModel, SEATS_RULE } from './fixtures'

/**
 * The examples strip under a column: one pill per example, its dot saying how it ran, its given / when / then on
 * the tooltip and, on a click, in a panel below the canvas. The steps used to be printed in the strip itself, where
 * a 112px strip held one or two examples and cut each line at the column's edge.
 *
 * happy-dom applies no stylesheet, so the look is read from the rules as text, as `cardLook.spec.ts` does.
 */
function rulesFor(selector: RegExp) {
  const style = source.slice(source.indexOf('>', source.indexOf('<style')) + 1).replace(/\/\*[\s\S]*?\*\//g, '')
  return [...style.matchAll(/([^{}]+)\{([^}]*)\}/g)]
    .map(([, s, body]) => ({ selector: s.trim(), body }))
    .filter((r) => r.selector.split(',').some((s: string) => selector.test(s.trim())))
}
const body = (selector: RegExp) => rulesFor(selector).map((r) => r.body).join(';')

const strip = (wrapper: VueWrapper) => wrapper.find('.em-slice[data-slice="EnrolStudent"] [data-testid="slice-examples"]')
const pill = (wrapper: VueWrapper, name: string) =>
  strip(wrapper).findAll('.em-example').find((p) => p.find('.em-example-name').text() === name)!
const panel = (wrapper: VueWrapper) => wrapper.find('[data-testid="example-panel"]')

const SEAT_LEFT = 'Enrol Student/Enrols a student with a seat left'
const FULL = 'Enrol Student/Refuses a full course'

describe('an example in the strip', () => {
  it('is a pill: a button with a dot and its name, and no steps', () => {
    const wrapper = mount(EventModelView, { props: { descriptor: examplesModel() } })
    const pills = strip(wrapper).findAll('.em-example')

    expect(pills.map((p) => p.element.tagName)).toEqual(['BUTTON', 'BUTTON'])
    expect(pills.every((p) => p.find('.em-example-dot').exists())).toBe(true)
    expect(pills.map((p) => p.find('.em-example-name').text())).toEqual([
      'Enrols a student with a seat left',
      'Refuses a full course'
    ])
    expect(strip(wrapper).findAll('.em-step')).toHaveLength(0)
  })

  it('carries its given / when / then on the tooltip', () => {
    const wrapper = mount(EventModelView, { props: { descriptor: examplesModel() } })

    expect(pill(wrapper, 'Refuses a full course').attributes('title')).toContain(
      'when EnrolStudent { CourseId: c-1, StudentId: s-2 } received'
    )
  })

  it('says how it ran from the host’s run evidence, with or without rules, and nothing without evidence', () => {
    const outcomes = { [SEAT_LEFT]: 'passed', [FULL]: 'notRun' } as const
    const plain = mount(EventModelView, { props: { descriptor: examplesModel(), sliceOutcomes: outcomes } })
    const ruled = mount(EventModelView, { props: { descriptor: rulesModel(), sliceOutcomes: { [SEAT_LEFT]: 'failed' } } })
    const quiet = mount(EventModelView, { props: { descriptor: examplesModel() } })

    expect(strip(plain).findAll('.em-example').map((p) => p.attributes('data-outcome'))).toEqual(['passed', 'notRun'])
    expect(pill(ruled, 'Enrols a student with a seat left').attributes('data-outcome')).toBe('failed')
    expect(pill(ruled, 'Refuses a full course').attributes('data-outcome')).toBeUndefined()
    expect(strip(quiet).findAll('.em-example').some((p) => p.attributes('data-outcome'))).toBe(false)
  })

  it('keeps its written status, so a pending example still reads as one', () => {
    const wrapper = mount(EventModelView, { props: { descriptor: examplesModel() } })

    expect(pill(wrapper, 'Refuses a full course').attributes('data-status')).toBe('Pending')
  })
})

describe('the example panel', () => {
  it('opens below the canvas on a click, with the example’s steps under their keywords', async () => {
    const wrapper = mount(EventModelView, { props: { descriptor: examplesModel() } })
    expect(panel(wrapper).exists()).toBe(false)

    await pill(wrapper, 'Refuses a full course').trigger('click')

    expect(panel(wrapper).exists()).toBe(true)
    expect(panel(wrapper).find('.em-panel-title').text()).toContain('Refuses a full course')
    expect(panel(wrapper).findAll('.em-gwt-key').map((k) => k.text())).toEqual(['given', 'when', 'then'])
    const steps = panel(wrapper).findAll('.em-gwt-step')
    expect(steps.map((s) => s.attributes('data-keyword'))).toEqual(['given', 'when', 'then', 'then'])
    expect(steps.map((s) => s.text())).toEqual([
      'CourseOpened { CourseId: c-1, Seats: 0 }',
      'EnrolStudent { CourseId: c-1, StudentId: s-2 } received',
      'refused: Course is full mentioning c-1',
      'nothing emitted'
    ])
    expect(steps[2]!.attributes('data-kind')).toBe('Refusal')
    expect(pill(wrapper, 'Refuses a full course').attributes('aria-expanded')).toBe('true')
    expect(pill(wrapper, 'Enrols a student with a seat left').attributes('aria-expanded')).toBe('false')
  })

  it('names the rule, the status and how it ran', async () => {
    const wrapper = mount(EventModelView, { props: { descriptor: rulesModel(), sliceOutcomes: { [FULL]: 'failed' } } })

    await pill(wrapper, 'Refuses a full course').trigger('click')

    expect(panel(wrapper).attributes('data-outcome')).toBe('failed')
    expect(panel(wrapper).find('.em-example-verdict').text()).toBe('failed')
    expect(panel(wrapper).find('[data-testid="example-rule"]').text()).toContain(SEATS_RULE)
    expect(panel(wrapper).find('.em-panel-title').text()).toContain('pending')
  })

  it('says so when a specification is bound by its name alone', async () => {
    const wrapper = mount(EventModelView, { props: { descriptor: rulesModel() } })

    await pill(wrapper, 'Bound by identity alone').trigger('click')

    expect(panel(wrapper).findAll('.em-gwt-step')).toHaveLength(0)
    expect(panel(wrapper).find('[data-testid="example-no-steps"]').exists()).toBe(true)
  })

  it('shows the lines by the model’s labels', async () => {
    const wrapper = mount(EventModelView, { props: { descriptor: labelledModel() } })

    await wrapper.find('.em-slice[data-slice="EnrolStudent"] .em-example').trigger('click')

    expect(panel(wrapper).findAll('.em-gwt-step').map((s) => s.text())).toContain(
      'Studierende eingeschrieben { Kurs: c-1, Studierende: s-1 }'
    )
  })

  it('closes on a second click of its pill, on its close button and on Esc', async () => {
    const wrapper = mount(EventModelView, { props: { descriptor: examplesModel() }, attachTo: document.body })

    await pill(wrapper, 'Refuses a full course').trigger('click')
    await pill(wrapper, 'Refuses a full course').trigger('click')
    expect(panel(wrapper).exists()).toBe(false)

    await pill(wrapper, 'Refuses a full course').trigger('click')
    await panel(wrapper).find('[data-testid="example-panel-close"]').trigger('click')
    expect(panel(wrapper).exists()).toBe(false)

    await pill(wrapper, 'Refuses a full course').trigger('click')
    window.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape' }))
    await wrapper.vm.$nextTick()
    expect(panel(wrapper).exists()).toBe(false)
    wrapper.unmount()
  })

  it('switches to another example on that example’s click', async () => {
    const wrapper = mount(EventModelView, { props: { descriptor: examplesModel() } })

    await pill(wrapper, 'Refuses a full course').trigger('click')
    await pill(wrapper, 'Enrols a student with a seat left').trigger('click')

    expect(panel(wrapper).find('.em-panel-title').text()).toContain('Enrols a student with a seat left')
  })

  it('leaves the selection alone and tells the host nothing: the pill is not the slice', async () => {
    const wrapper = mount(EventModelView, { props: { descriptor: examplesModel() } })

    await pill(wrapper, 'Refuses a full course').trigger('click')

    expect(wrapper.emitted('slice-click')).toBeUndefined()
    expect(wrapper.emitted('element-click')).toBeUndefined()
    expect(wrapper.find('.em-slice[data-selected]').exists()).toBe(false)
  })
})

describe('the pill stylesheet', () => {
  it('draws a pill on the surface colour, with a strong edge and a 12px name', () => {
    const rule = body(/^\.em-example$/)

    expect(rule).toMatch(/border:\s*1px solid var\(--em-pill-edge, var\(--_em-pill-edge, #d5d1c7\)\)/)
    expect(rule).toMatch(/border-radius:\s*999px/)
    expect(rule).toMatch(/background:\s*var\(--em-pill, var\(--_em-pill, #ffffff\)\)/)
    expect(rule).toMatch(/font-size:\s*12px/)
    expect(body(/^\.em-example:hover$/)).toMatch(/border-color:\s*color-mix\(in srgb, currentColor 55%, transparent\)/)
  })

  it('fills the dot in the passed or failed colour, rings it in the drift colour for not run, and plain for no evidence', () => {
    expect(body(/^\.em-example\[data-outcome='passed'\] \.em-example-dot$/)).toMatch(/background:\s*var\(--em-status-passed, /)
    expect(body(/^\.em-example\[data-outcome='failed'\] \.em-example-dot$/)).toMatch(/background:\s*var\(--em-status-failed, /)
    expect(body(/^\.em-example\[data-outcome='notRun'\] \.em-example-dot$/)).toMatch(/border-color:\s*var\(--em-status-drift, /)
    expect(body(/^\.em-example-dot$/)).toMatch(/border:\s*1\.5px solid var\(--em-example-dot-ring, var\(--_em-example-dot-ring, #c9cdd3\)\)/)
  })

  it('tints a failed example’s pill red', () => {
    const failed = body(/^\.em-example\[data-outcome='failed'\]$/)

    expect(failed).toMatch(/background:\s*color-mix\(in srgb, var\(--em-status-failed, [^;]+\) 10%, transparent\)/)
    expect(failed).toMatch(/border-color:\s*color-mix\(in srgb, var\(--em-status-failed, [^;]+\) 45%, transparent\)/)
  })
})
