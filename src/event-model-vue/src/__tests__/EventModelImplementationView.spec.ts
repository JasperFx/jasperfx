import { mount, type VueWrapper } from '@vue/test-utils'
import { afterEach, describe, expect, it } from 'vitest'
import EventModelView from '../EventModelView.vue'
import type { EventModelDescriptor } from '../types'
import { TECHNICAL_QUERY, enrolmentModel, technicalModel } from './fixtures'

/**
 * The behaviour view and the implementation view: the canvas as an Event Modeling board, or with the handlers,
 * aggregates, messages and projections that say how the code does it. Which cards and arrows a hidden kind costs
 * is pinned in `layout.spec.ts` and `technical.spec.ts`; this file is about the control and what else follows it.
 */
const mounted: VueWrapper[] = []

function canvas(descriptor: EventModelDescriptor, props: Record<string, unknown> = {}) {
  const wrapper = mount(EventModelView, { props: { descriptor, ...props }, attachTo: document.body })
  mounted.push(wrapper)
  return wrapper
}

afterEach(() => {
  while (mounted.length > 0) mounted.pop()!.unmount()
})

const toggle = (wrapper: VueWrapper) => wrapper.find('[data-testid="implementation-toggle"]')
const kinds = (wrapper: VueWrapper) => new Set(wrapper.findAll('.em-card').map((c) => c.attributes('data-kind')))
const card = (wrapper: VueWrapper, kind: string, label: string) =>
  wrapper.findAll('.em-card').find((c) => c.attributes('data-kind') === kind && c.text().includes(label))!
const edges = (wrapper: VueWrapper) => wrapper.findAll('.em-edge').map((e) => [e.attributes('data-from'), e.attributes('data-to')])
const lastViewport = (wrapper: VueWrapper) => {
  const reports = wrapper.emitted('viewport-change') ?? []
  return reports[reports.length - 1]?.[0] as Record<string, unknown> | undefined
}

describe('EventModelView behaviour and implementation views', () => {
  it('starts in the implementation view, every card drawn, the button offering to hide it', () => {
    const wrapper = canvas(technicalModel())

    expect(toggle(wrapper).text()).toBe('Hide implementation')
    expect(toggle(wrapper).attributes('title')).toContain('Hide the handlers')
    expect(kinds(wrapper)).toEqual(new Set(['Trigger', 'Command', 'Handler', 'Aggregate', 'Event', 'Message', 'ExternalSystem', 'Projection', 'ReadModel']))
  })

  it('names what a click does, so the button carries no pressed state', async () => {
    const wrapper = canvas(technicalModel())
    expect(toggle(wrapper).attributes('aria-pressed')).toBeUndefined()

    await toggle(wrapper).trigger('click')
    expect(toggle(wrapper).attributes('aria-pressed')).toBeUndefined()
  })

  it('moves and narrows no slice when the view flips, so a slice name keeps its room', async () => {
    const wrapper = canvas(technicalModel())
    const geometry = () =>
      wrapper.findAll('.em-slice').map((s) => {
        const style = (s.element as HTMLElement).style
        return [s.attributes('data-slice'), style.left, style.width]
      })
    const implementation = geometry()

    await toggle(wrapper).trigger('click')

    expect(geometry()).toEqual(implementation)
  })

  it('hides the implementation when clicked, and draws the arrows past the hidden cards', async () => {
    const wrapper = canvas(technicalModel())

    await toggle(wrapper).trigger('click')

    expect(toggle(wrapper).text()).toBe('Show implementation')
    expect(toggle(wrapper).attributes('title')).toContain('Show how the code does it')
    expect(kinds(wrapper)).toEqual(new Set(['Trigger', 'Command', 'Event', 'ExternalSystem', 'ReadModel']))
    expect(edges(wrapper)).toContainEqual(['OpenCourse/Command/School.OpenCourse', 'OpenCourse/Event/School.CourseOpened'])
    expect(edges(wrapper)).toContainEqual([`${TECHNICAL_QUERY}/ReadModel/School.CourseOverview`, `${TECHNICAL_QUERY}/Trigger/${TECHNICAL_QUERY}`])

    await toggle(wrapper).trigger('click')
    expect(toggle(wrapper).text()).toBe('Hide implementation')
    expect(kinds(wrapper).has('Handler')).toBe(true)
  })

  it('starts in the behaviour view when the host asks, and follows the host when it changes its mind', async () => {
    const wrapper = canvas(technicalModel(), { technicalDetail: false })
    expect(kinds(wrapper).has('Handler')).toBe(false)

    await wrapper.setProps({ technicalDetail: true })
    expect(kinds(wrapper).has('Handler')).toBe(true)
  })

  it('takes the view a link carried over the host’s default', () => {
    const wrapper = canvas(technicalModel(), { initialViewport: { technicalDetail: false } })

    expect(toggle(wrapper).text()).toBe('Show implementation')
    expect(kinds(wrapper).has('Projection')).toBe(false)
  })

  it('reports the view with the viewport, so a host can keep it', async () => {
    const wrapper = canvas(technicalModel())

    await toggle(wrapper).trigger('click')
    expect(lastViewport(wrapper)?.technicalDetail).toBe(false)

    await toggle(wrapper).trigger('click')
    expect(lastViewport(wrapper)?.technicalDetail).toBe(true)
  })

  it('selects the slice of a selected card the behaviour view hides, rather than a card nobody can see', async () => {
    const wrapper = canvas(technicalModel())

    await card(wrapper, 'Handler', 'OpenCourseEndpoint').trigger('click')
    await toggle(wrapper).trigger('click')

    expect(wrapper.find('[data-slice="OpenCourse"]').attributes('data-selected')).toBe('true')
    expect(lastViewport(wrapper)?.selection).toBe('slice:OpenCourse')
  })

  it('selects the slice when a link to a hidden card opens in the behaviour view', async () => {
    const wrapper = canvas(technicalModel(), {
      initialViewport: { technicalDetail: false, selection: 'element:OpenCourse/Handler/School.OpenCourseEndpoint' }
    })
    // The link is restored on mount, so the canvas shows it one render later.
    await wrapper.vm.$nextTick()

    expect(wrapper.find('[data-slice="OpenCourse"]').attributes('data-selected')).toBe('true')
  })

  it('moves a disagreement about a hidden card onto its slice header', async () => {
    const model = technicalModel()
    const text = 'HandlerType: the sources name different handlers'
    model.slices![0].hotspots = [
      {
        origin: 'SourceDisagreement',
        text,
        role: 'HandlerType',
        winningClaim: { provenance: 'Derived', value: 'OpenCourseEndpoint' },
        losingClaim: { provenance: 'Declared', value: 'OpenCourseHandler' }
      }
    ]
    model.slices![0].elements!.push({ id: `OpenCourse/Hotspot/${text}`, kind: 'Hotspot', lane: 'Wireframe', label: text })
    const wrapper = canvas(model)
    const header = () => wrapper.find('[data-slice="OpenCourse"] [data-testid="slice-disagreement"]')

    expect(card(wrapper, 'Handler', 'OpenCourseEndpoint').attributes('data-disagreement')).toBe('true')
    expect(header().exists()).toBe(false)

    await toggle(wrapper).trigger('click')
    expect(header().exists()).toBe(true)
  })
})

describe('EventModelView behaviour and implementation views — consistency boundaries', () => {
  const enrol = (wrapper: VueWrapper) => wrapper.find('[data-slice="EnrolStudent"]')

  it('shows the boundary, its tags and the tag of a field only in the implementation view', async () => {
    const wrapper = canvas(enrolmentModel())
    const event = () => card(wrapper, 'Event', 'StudentEnrolled')

    await enrol(wrapper).find('.em-slice-name').trigger('click')
    expect(enrol(wrapper).attributes('data-dcb')).toBe('true')
    expect(event().find('[data-testid="card-tags"]').exists()).toBe(true)
    expect(event().attributes('title')).toContain('Tags: courseId, studentId')
    expect(wrapper.find('[data-testid="consistency-boundary"]').exists()).toBe(true)

    await event().trigger('click')
    expect(wrapper.find('[data-testid="field-panel"] .em-tag').exists()).toBe(true)

    await toggle(wrapper).trigger('click')
    expect(enrol(wrapper).attributes('data-dcb')).toBeUndefined()
    expect(event().find('[data-testid="card-tags"]').exists()).toBe(false)
    expect(event().attributes('data-tags')).toBeUndefined()
    expect(event().attributes('title')).not.toContain('Tags:')
    expect(wrapper.find('[data-testid="consistency-boundary"]').exists()).toBe(false)
    // The fields stay: only the tag, which says how the code stays consistent, goes.
    expect(wrapper.find('[data-testid="field-panel"]').exists()).toBe(true)
    expect(wrapper.find('[data-testid="field-panel"] .em-tag').exists()).toBe(false)
  })
})
