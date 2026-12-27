import { mount } from '@vue/test-utils'
import { describe, expect, it } from 'vitest'
import EventModelView from '../EventModelView.vue'
import { EXAMPLES_HEIGHT, layoutEventModel } from '../layout'
import { actText, exampleText, examplesOf, hasExamples, outcomeText, scenarioOf, stepsOf, valuesText } from '../specifications'
import { labelsOf } from '../labels'
import type { EventModelDescriptor, TypeDescriptor } from '../types'
import { enrolmentModel, examplesModel, labelledModel } from './fixtures'

/**
 * jasperfx#1300 — a specification's body on the descriptor: the given / when / then lines a slice column
 * shows for its examples, with the verdict badge left exactly as it was.
 */
describe('specification bodies (jasperfx#1300)', () => {
  it('finds the specifications of a slice that carry a body, and none where there is none', () => {
    const model = examplesModel()
    expect(examplesOf(model.slices![0]).map((s) => s.identity)).toEqual([
      'Enrol Student/Enrols a student with a seat left',
      'Enrol Student/Refuses a full course'
    ])
    expect(hasExamples(model.slices![1])).toBe(false)
    expect(hasExamples(enrolmentModel().slices![0])).toBe(false)
    expect(hasExamples(null)).toBe(false)
  })

  it('lowers a body to given / when / then lines in order', () => {
    const body = examplesOf(examplesModel().slices![0])[0].body
    expect(stepsOf(body).map((s) => `${s.keyword} ${s.text}`)).toEqual([
      'given actor Student',
      'given CourseOpened { CourseId: c-1, Seats: 2 } on CourseEnrolment tagged { courseId: c-1 }',
      'given StudentEnrolled { CourseId: c-1, StudentId: s-1 }',
      'given StudentSchedule { Id: s-2 }',
      'when POST /courses/{courseId}/enrol EnrolStudent { StudentId: s-2 }',
      'then StudentEnrolled { CourseId: c-1, StudentId: s-2 } on CourseEnrolment ignoring EnrolledAt',
      'then StudentSchedule exactly 1 row',
      'then SendWelcome { StudentId: s-2 } scheduled'
    ])
    expect(stepsOf(body).map((s) => s.kind)).toEqual([
      'Actor', 'GivenEvent', 'GivenEvent', 'Context', 'HttpRequest', 'EventEmitted', 'ReadModel', 'MessageCaused'
    ])
    expect(stepsOf(null)).toEqual([])
    expect(stepsOf({})).toEqual([])
  })

  it('lowers the events another writer saves while the act runs after the givens and before the act (jasperfx#1547)', () => {
    const steps = stepsOf({
      givenEvents: [{ event: 'CabCommissioned', values: { Number: '11' }, stream: 'Cab' }],
      concurrentEvents: [{ event: 'CabCommissioned', values: { Number: '12' }, stream: 'Cab', tags: { cabNumber: '12' } }],
      act: { kind: 'HttpRequest', method: 'POST', route: '/cabs', subject: 'CommissionCab', values: { Number: '12' } },
      outcomes: [{ kind: 'Refusal', reason: 'There is already a cab 12' }]
    })
    expect(steps.map((s) => `${s.keyword} ${s.text}`)).toEqual([
      'given CabCommissioned { Number: 11 } on Cab',
      'given while the act runs, a concurrent writer appends CabCommissioned { Number: 12 } to Cab tagged { cabNumber: 12 }',
      'when POST /cabs CommissionCab { Number: 12 }',
      'then refused: There is already a cab 12'
    ])
    expect(steps.map((s) => s.kind)).toEqual(['GivenEvent', 'ConcurrentEvent', 'HttpRequest', 'Refusal'])
    expect(stepsOf({ concurrentEvents: [{ event: 'CabCommissioned' }] })[0].text)
      .toBe('while the act runs, a concurrent writer appends CabCommissioned')
    expect(stepsOf({ concurrentEvents: null })).toEqual([])
  })

  it('has words for every act and outcome kind, and a name for one it does not know', () => {
    expect(actText({ kind: 'MessageReceived', subject: 'EnrolStudent', values: { CourseId: 'c-1' } })).toBe('EnrolStudent { CourseId: c-1 } received')
    expect(actText({ kind: 'MessagePublished', subject: 'SeatReleased' })).toBe('SeatReleased published')
    expect(actText({ kind: 'HttpRequest', method: 'DELETE', route: '/courses/c-1' })).toBe('DELETE /courses/c-1')
    expect(actText({ kind: 'ReadModelQueried', subject: 'CourseList', values: { term: 'spring' } })).toBe('CourseList queried { term: spring }')
    expect(actText({ kind: 'TimeAdvances', by: '2 days' })).toBe('time advances by 2 days')
    expect(actText({ kind: 'ForeignEventReceived', subject: 'PaymentCaptured' })).toBe('PaymentCaptured arrives from outside')
    expect(actText({ kind: 'ScheduledMessagesExecute' })).toBe('scheduled messages execute')
    expect(actText({ kind: 'SomethingNewer', subject: 'X' })).toBe('SomethingNewer X')

    expect(outcomeText({ kind: 'EventEmitted', subject: 'StudentEnrolled' })).toBe('StudentEnrolled')
    expect(outcomeText({ kind: 'ReadModel', subject: 'StudentSchedule', shape: 'Single' })).toBe('StudentSchedule exists')
    expect(outcomeText({ kind: 'ReadModel', subject: 'StudentSchedule', shape: 'Partial', values: { Courses: '1' } })).toBe('StudentSchedule { Courses: 1 }')
    expect(outcomeText({ kind: 'ReadModel', subject: 'CourseList', shape: 'Rows', match: 'Subset', rows: [{}, {}] })).toBe('CourseList containing 2 rows')
    expect(outcomeText({ kind: 'ReadModel', subject: 'CourseList', shape: 'None' })).toBe('no CourseList')
    expect(outcomeText({ kind: 'Refusal', reason: 'Course is full', refusalKind: 'Refused', mentioned: ['c-1'] })).toBe('refused: Course is full mentioning c-1')
    expect(outcomeText({ kind: 'Refusal', reason: 'No such course', refusalKind: 'NotFound' })).toBe('refused: No such course (NotFound)')
    expect(outcomeText({ kind: 'MessageCaused', subject: 'SendWelcome' })).toBe('SendWelcome sent')
    expect(outcomeText({ kind: 'BoundaryExpectation', query: '{ tags: [courseId:c-1] }', conflicting: ['StudentEnrolled'], notConflicting: ['StudentWithdrew'] }))
      .toBe('boundary { tags: [courseId:c-1] }; conflicts with StudentEnrolled; not with StudentWithdrew')
    expect(outcomeText({ kind: 'NothingEmitted' })).toBe('nothing emitted')
    expect(outcomeText({ kind: 'SomethingNewer' })).toBe('SomethingNewer')

    expect(valuesText({})).toBe('')
    expect(valuesText(null)).toBe('')
  })

  it('reads the scenario off the identity, and writes the whole example as text', () => {
    const [enrols, refuses] = examplesOf(examplesModel().slices![0])
    expect(scenarioOf(enrols)).toBe('Enrols a student with a seat left')
    expect(scenarioOf({ identity: 'NoSlash' })).toBe('NoSlash')
    expect(scenarioOf({ identity: 'a/b', scenario: 'Given' })).toBe('Given')

    const text = exampleText(refuses)
    expect(text.split('\n')[0]).toBe('Refuses a full course (pending)')
    expect(text).toContain('then refused: Course is full mentioning c-1')
    expect(exampleText(enrols)).toContain('Rule: A course has a fixed number of seats')
  })

  it('makes room under the lanes only when a drawn, expanded slice has an example', () => {
    const plain = layoutEventModel(enrolmentModel())
    const withExamples = layoutEventModel(examplesModel())
    expect(plain.examplesHeight).toBe(0)
    expect(withExamples.examplesHeight).toBe(EXAMPLES_HEIGHT)
    expect(withExamples.height).toBe(plain.height + EXAMPLES_HEIGHT)
    // the lanes themselves do not move
    expect(withExamples.lanes.map((l) => l.y)).toEqual(plain.lanes.map((l) => l.y))

    expect(layoutEventModel(examplesModel(), { collapsedSlices: new Set(['EnrolStudent']) }).examplesHeight).toBe(0)
    expect(layoutEventModel(examplesModel(), { hiddenSlices: new Set(['EnrolStudent']) }).examplesHeight).toBe(0)
  })

  it('shows the examples on the slice column, and nothing on a slice bound by identity alone', () => {
    const wrapper = mount(EventModelView, { props: { descriptor: examplesModel() } })

    const strip = wrapper.find('.em-slice[data-slice="EnrolStudent"] [data-testid="slice-examples"]')
    expect(strip.exists()).toBe(true)
    expect(strip.attributes('data-count')).toBe('2')
    expect(strip.attributes('style')).toContain(`height: ${EXAMPLES_HEIGHT}px`)

    const examples = strip.findAll('.em-example')
    expect(examples.map((e) => e.find('.em-example-name').text())).toEqual([
      'Enrols a student with a seat left',
      'Refuses a full course'
    ])
    expect(examples[0].attributes('data-status')).toBe('Normal')
    expect(examples[1].attributes('data-status')).toBe('Pending')
    expect(examples[1].attributes('title')).toContain('when EnrolStudent { CourseId: c-1, StudentId: s-2 } received')

    // The steps are on the tooltip and, on a click, in the example panel (specPills.spec.ts), not in the strip.
    expect(strip.findAll('.em-step')).toHaveLength(0)

    expect(wrapper.find('.em-slice[data-slice="StudentSchedule"] [data-testid="slice-examples"]').exists()).toBe(false)
    expect(wrapper.find('.em-slice[data-slice="RecordPayment"] [data-testid="slice-examples"]').exists()).toBe(false)
  })

  it('leaves the verdict badge as it was: the count, and the host’s run evidence', () => {
    const quiet = mount(EventModelView, { props: { descriptor: examplesModel() } })
    const badge = quiet.find('.em-slice[data-slice="EnrolStudent"] .em-slice-specs')
    expect(badge.text()).toBe('3 specs')
    expect(badge.attributes('data-outcome')).toBeUndefined()
    expect(quiet.find('.em-slice[data-slice="EnrolStudent"]').attributes('data-outcome')).toBeUndefined()

    const judged = mount(EventModelView, {
      props: {
        descriptor: examplesModel(),
        sliceOutcomes: {
          'Enrol Student/Enrols a student with a seat left': 'passed',
          'Enrol Student/Refuses a full course': 'failed',
          'Enrol Student/Bound by identity alone': 'passed'
        }
      }
    })
    expect(judged.find('.em-slice[data-slice="EnrolStudent"]').attributes('data-outcome')).toBe('failed')
    expect(judged.find('.em-slice[data-slice="EnrolStudent"] .em-slice-specs').attributes('data-outcome')).toBe('failed')
    // the examples strip is the same whatever the verdict
    expect(judged.find('.em-slice[data-slice="EnrolStudent"] [data-testid="slice-examples"]').attributes('data-count')).toBe('2')
  })

  it('renders a model with no bodies exactly as before', () => {
    const wrapper = mount(EventModelView, { props: { descriptor: enrolmentModel() } })
    expect(wrapper.find('[data-testid="slice-examples"]').exists()).toBe(false)
  })
})

/**
 * Event Model labels: a specification body names types and fields by the code's short names, because the spec
 * is written against the code. The lines a stakeholder reads show them through the model's labels instead,
 * wherever the short name is the model's one type of that name; anything else stays as written.
 */
describe('specification bodies in the domain language (event-model labels)', () => {
  it('shows subjects, streams and the keys of their values by the labels', () => {
    const model = labelledModel()
    const body = examplesOf(model.slices![0])[0].body

    expect(stepsOf(body, labelsOf(model)).map((s) => `${s.keyword} ${s.text}`)).toEqual([
      'given actor Student',
      'given Kurs eröffnet { CourseId: c-1, Seats: 2 } on Kursbelegung tagged { courseId: c-1 }',
      'given Studierende eingeschrieben { Kurs: c-1, Studierende: s-1 }',
      'given Stundenplan { Id: s-2 }',
      'when POST /courses/{courseId}/enrol Studierende einschreiben { Studierende: s-2 }',
      'then Studierende eingeschrieben { Kurs: c-1, Studierende: s-2 } on Kursbelegung ignoring Eingeschrieben am',
      'then Stundenplan exactly 1 row',
      'then SendWelcome { StudentId: s-2 } scheduled'
    ])
  })

  it('labels the act and the outcomes of every kind, and the example’s tooltip', () => {
    const model = labelledModel()
    const labels = labelsOf(model)
    const refusal = examplesOf(model.slices![0])[1]

    expect(actText(refusal.body.act!, labels)).toBe('Studierende einschreiben { Kurs: c-1, Studierende: s-2 } received')
    expect(outcomeText({ kind: 'ReadModel', subject: 'StudentSchedule', shape: 'None' }, labels)).toBe('no Stundenplan')
    expect(outcomeText({ kind: 'ReadModel', subject: 'StudentSchedule', shape: 'Single' }, labels)).toBe('Stundenplan exists')
    expect(exampleText(refusal, labels)).toContain('when Studierende einschreiben { Kurs: c-1, Studierende: s-2 } received')
  })

  it('reads as written without labels, and for a model that has none', () => {
    const plain = stepsOf(examplesOf(examplesModel().slices![0])[0].body).map((s) => s.text)

    expect(stepsOf(examplesOf(labelledModel().slices![0])[0].body).map((s) => s.text)).toEqual(plain)
    expect(
      stepsOf(examplesOf(examplesModel().slices![0])[0].body, labelsOf(examplesModel())).map((s) => s.text)
    ).toEqual(plain)
  })

  it('draws the labelled lines on the example’s tooltip', () => {
    const wrapper = mount(EventModelView, { props: { descriptor: labelledModel() } })
    const example = wrapper.find('.em-slice[data-slice="EnrolStudent"] .em-example')

    expect(example.attributes('title')).toContain('given Studierende eingeschrieben { Kurs: c-1, Studierende: s-1 }')
    expect(example.attributes('title')).toContain('then Stundenplan exactly 1 row')
  })
})

/**
 * jasperfx#1369: an enum value in a specification body reads by its member's `[EventModelLabel]`, which the
 * producer sends as `memberLabels` on the enum's type descriptor. The field's type comes from the model's shapes.
 */
describe('enum values in specification bodies (event-model labels)', () => {
  const status: TypeDescriptor = {
    name: 'ClaimStatus',
    fullName: 'Claims.ClaimStatus',
    assemblyName: 'Claims',
    memberLabels: { Open: 'Offen', Closed: 'Geschlossen' }
  }
  const peril: TypeDescriptor = {
    name: 'Peril',
    fullName: 'Claims.Peril',
    assemblyName: 'Claims',
    memberLabels: { Fire: 'Feuer', Water: 'Wasser' }
  }
  const claimFiled: TypeDescriptor = { name: 'ClaimFiled', fullName: 'Claims.ClaimFiled', assemblyName: 'Claims', label: 'Schaden erfasst' }
  const fileClaim: TypeDescriptor = { name: 'FileClaim', fullName: 'Claims.FileClaim', assemblyName: 'Claims' }

  function claimsModel(): EventModelDescriptor {
    return {
      name: 'Claims',
      slices: [
        {
          name: 'FileClaim',
          pattern: 'Command',
          elements: [
            { id: 'FileClaim/Command/Claims.FileClaim', kind: 'Command', lane: 'Command', label: 'FileClaim', type: fileClaim },
            { id: 'FileClaim/Event/Claims.ClaimFiled', kind: 'Event', lane: 'EventStream', label: 'Schaden erfasst', type: claimFiled }
          ],
          specifications: [
            {
              identity: 'File Claim/Files an open claim',
              body: {
                givenEvents: [{ event: 'ClaimFiled', values: { ClaimId: 'c-1', Status: 'Closed', Perils: 'Fire, Water' } }],
                act: { kind: 'MessageReceived', subject: 'FileClaim', values: { ClaimId: 'c-2', Status: 'Open' } },
                outcomes: [
                  { kind: 'EventEmitted', subject: 'ClaimFiled', values: { ClaimId: 'c-2', Status: 'Open', Perils: 'Fire, Hail' } },
                  { kind: 'EventEmitted', subject: 'ClaimFiled', values: { ClaimId: 'c-3', Status: 'Archived', Note: 'Open' } }
                ]
              }
            }
          ]
        }
      ],
      shapes: [
        {
          type: claimFiled,
          fields: [
            { name: 'ClaimId', type: { name: 'Guid', fullName: 'System.Guid', assemblyName: 'System.Private.CoreLib' } },
            { name: 'Status', type: status },
            { name: 'Perils', type: peril },
            { name: 'Note', type: { name: 'String', fullName: 'System.String', assemblyName: 'System.Private.CoreLib' } }
          ]
        },
        { type: fileClaim, fields: [{ name: 'ClaimId', type: { name: 'Guid' } }, { name: 'Status', type: status }] }
      ]
    }
  }

  it('shows an enum value by its member’s label, a flags combination by each member’s, and anything else as written', () => {
    const model = claimsModel()
    const body = examplesOf(model.slices![0])[0].body

    expect(stepsOf(body, labelsOf(model)).map((s) => `${s.keyword} ${s.text}`)).toEqual([
      'given Schaden erfasst { ClaimId: c-1, Status: Geschlossen, Perils: Feuer, Wasser }',
      'when FileClaim { ClaimId: c-2, Status: Offen } received',
      // Hail has no label, so the combination stays as written rather than half translated
      'then Schaden erfasst { ClaimId: c-2, Status: Offen, Perils: Fire, Hail }',
      // Archived has no label; Note is a string that happens to say Open
      'then Schaden erfasst { ClaimId: c-3, Status: Archived, Note: Open }'
    ])
  })

  it('reads every value as written without labels', () => {
    const model = claimsModel()
    const body = examplesOf(model.slices![0])[0].body

    expect(stepsOf(body).map((s) => s.text)).toEqual([
      'ClaimFiled { ClaimId: c-1, Status: Closed, Perils: Fire, Water }',
      'FileClaim { ClaimId: c-2, Status: Open } received',
      'ClaimFiled { ClaimId: c-2, Status: Open, Perils: Fire, Hail }',
      'ClaimFiled { ClaimId: c-3, Status: Archived, Note: Open }'
    ])
  })

  it('draws the labelled values on the example’s tooltip', () => {
    const wrapper = mount(EventModelView, { props: { descriptor: claimsModel() } })
    const example = wrapper.find('.em-slice[data-slice="FileClaim"] .em-example')

    expect(example.attributes('title')).toContain('when FileClaim { ClaimId: c-2, Status: Offen } received')
  })
})
