import { mount, type VueWrapper } from '@vue/test-utils'
import { describe, expect, it } from 'vitest'
import EventModelView from '../EventModelView.vue'
import { examplesModel, labelledModel, twoAggregateModel, withLabels } from './fixtures'

/**
 * Event Model labels on the canvas: a model whose code is in one language shows the domain's own words on its
 * cards, slice headers, fields panel, stream rows, consistency-boundary panel and breadcrumbs. The code name
 * stays one hover away, every key and id stays on names, and hotspot texts stay as written, because they are
 * findings for the developers.
 */
describe('the canvas in the domain language (event-model labels)', () => {
  function card(wrapper: VueWrapper, kind: string, text: string) {
    return wrapper.findAll('.em-card').find((c) => c.attributes('data-kind') === kind && c.text().includes(text))!
  }

  it('heads a labelled slice with its label, keyed and clicked by its name, with the name on hover', async () => {
    const wrapper = mount(EventModelView, { props: { descriptor: labelledModel() } })

    const header = wrapper.find('.em-slice[data-slice="EnrolStudent"] .em-slice-name')
    expect(header.text()).toBe('Studierende einschreiben')
    expect(header.attributes('title')).toBe(
      'Studierende einschreiben\nEnrolStudent\nA student takes a seat on a course with room left.'
    )

    await header.trigger('click')
    expect(wrapper.emitted('slice-click')![0][0]).toMatchObject({ name: 'EnrolStudent' })

    // A slice nobody labelled reads exactly as before
    const digest = wrapper.find('.em-slice[data-slice="SendWeeklyDigest"] .em-slice-name')
    expect(digest.text()).toBe('SendWeeklyDigest')
    expect(digest.attributes('title')).toBe('SendWeeklyDigest')
  })

  it('names the slice by its label on the collapse and focus controls', () => {
    const wrapper = mount(EventModelView, { props: { descriptor: labelledModel() } })
    const column = wrapper.find('.em-slice[data-slice="StudentSchedule"]')
    expect(column.find('.em-slice-focus').attributes('title')).toBe('Focus Stundenplan and its neighbours')
  })

  it('shows a labelled card by its label, with the label and the full code name on hover', () => {
    const wrapper = mount(EventModelView, { props: { descriptor: labelledModel() } })

    const command = card(wrapper, 'Command', 'Studierende einschreiben')
    expect(command.attributes('title')!.split('\n').slice(0, 2)).toEqual(['Studierende einschreiben', 'School.EnrolStudent'])

    // An unlabelled card's tooltip still leads with its full name
    const digest = card(wrapper, 'Command', 'SendWeeklyDigest')
    expect(digest.attributes('title')!.split('\n')[0]).toBe('School.SendWeeklyDigest')
  })

  it('lists the fields of a labelled card by their labels, picked and keyed by their names', async () => {
    const wrapper = mount(EventModelView, { props: { descriptor: labelledModel() } })
    await card(wrapper, 'Event', 'Studierende eingeschrieben').trigger('click')

    const panel = wrapper.find('[data-testid="field-panel"]')
    expect(panel.find('.em-panel-title').text()).toBe('Fields — Studierende eingeschrieben')
    expect(panel.findAll('.em-field-name').map((f) => f.text())).toEqual([
      'Kurs: CourseId', 'Studierende: StudentId', 'Eingeschrieben am: DateTimeOffset', 'Seat: Int32'
    ])
    expect(panel.findAll('.em-field').map((f) => f.attributes('data-field'))).toEqual(['CourseId', 'StudentId', 'EnrolledAt', 'Seat'])
    expect(panel.find('.em-field[data-field="CourseId"] .em-field-pick').attributes('title')).toBe('Kurs: CourseId\nCourseId: CourseId')
    expect(panel.find('.em-field[data-field="Seat"] .em-field-pick').attributes('title')).toBeUndefined()
    expect(panel.find('.em-field[data-field="Seat"]').attributes('data-unmatched')).toBe('true')

    // The trail still joins on names
    await panel.find('.em-field[data-field="CourseId"] .em-field-pick').trigger('click')
    expect(card(wrapper, 'Command', 'Studierende einschreiben').attributes('data-trail')).toBe('on')
  })

  it('shows where a mapped field comes from by its source’s labels', async () => {
    const wrapper = mount(EventModelView, { props: { descriptor: labelledModel() } })
    const schedule = wrapper
      .findAll('.em-card')
      .find((c) => c.attributes('data-kind') === 'ReadModel' && c.text().includes('Stundenplan'))!
    await schedule.trigger('click')

    expect(wrapper.find('.em-field[data-field="Courses"] .em-field-name').text()).toBe('Kurse: CourseId[]')
    expect(wrapper.find('.em-field[data-field="Courses"] .em-field-mapping').text()).toBe('← Studierende eingeschrieben.Kurs')
  })

  it('names what a consistency boundary reads by its labels, and keeps the query in code', async () => {
    const wrapper = mount(EventModelView, { props: { descriptor: labelledModel() } })
    await wrapper.find('.em-slice[data-slice="EnrolStudent"] .em-slice-name').trigger('click')

    const panel = wrapper.find('[data-testid="consistency-boundary"]')
    expect(panel.find('.em-panel-title').text()).toBe('Consistency boundary — Studierende einschreiben')
    expect(panel.findAll('.em-boundary-read').map((r) => r.findAll('td').slice(0, 2).map((d) => d.text()))).toEqual([
      ['Model Kursbelegung', 'Studierende eingeschrieben, Kurs eröffnet'],
      ['Projection Stundenplan', 'Studierende eingeschrieben, Studierende abgemeldet']
    ])
    expect(panel.find('[data-testid="boundary-untagged"]').text()).toContain('Belegungsbericht')
    // The query is the dcb.events query, written for the developers
    expect(panel.find('[data-testid="boundary-query"]').text()).toContain('{ types: [StudentEnrolled, CourseOpened], tags: [courseId:command.CourseId] }')
  })

  it('captions a stream row by its aggregate’s label, with the full name on hover', () => {
    const model = withLabels(twoAggregateModel(), { 'Bank.Account': 'Konto' })
    const wrapper = mount(EventModelView, { props: { descriptor: model } })

    const rows = wrapper.findAll('.em-stream-row-label')
    expect(rows.map((r) => r.text())).toEqual(['Konto', 'Wallet', '—'])
    expect(rows[0].attributes('title')).toBe('Konto\nBank.Account')
    expect(rows[1].attributes('title')).toBe('Wallet')
  })

  it('names the focused slice by its label in the breadcrumb', async () => {
    const wrapper = mount(EventModelView, { props: { descriptor: labelledModel() } })
    await wrapper.find('.em-slice[data-slice="EnrolStudent"] .em-slice-focus').trigger('click')

    expect(wrapper.findAll('.em-crumb').map((c) => c.text())).toEqual(['Enrolments', 'Studierende einschreiben'])
  })

  it('finds a slice by its label in the filter bar', async () => {
    const wrapper = mount(EventModelView, { props: { descriptor: labelledModel() } })
    await wrapper.find('[data-testid="filter-search"]').setValue('Stundenplan')

    expect(wrapper.findAll('.em-slice').map((s) => s.attributes('data-slice'))).toEqual(['StudentSchedule'])
  })

  it('draws the same slices, cards and edges as the unlabelled model', () => {
    const plain = mount(EventModelView, { props: { descriptor: examplesModel() } })
    const labelled = mount(EventModelView, { props: { descriptor: labelledModel() } })

    const slices = (w: VueWrapper) => w.findAll('.em-slice').map((s) => s.attributes('data-slice'))
    const cards = (w: VueWrapper) => w.findAll('.em-card').map((c) => `${c.attributes('data-kind')} ${c.attributes('data-lane')}`)
    expect(slices(labelled)).toEqual(slices(plain))
    expect(cards(labelled)).toEqual(cards(plain))
    expect(labelled.findAll('.em-edges path').length).toBe(plain.findAll('.em-edges path').length)
  })
})
