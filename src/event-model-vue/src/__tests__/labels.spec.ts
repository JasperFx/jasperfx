import { describe, expect, it } from 'vitest'
import { fieldLabel, fieldTitle, mappingLabel } from '../fields'
import { breadcrumbFor } from '../focus'
import { labelsOf, sliceLabelOf, typeLabel } from '../labels'
import type { EventModelDescriptor, TypeDescriptor } from '../types'
import { enrolmentModel, labelledModel } from './fixtures'

/**
 * Event Model labels: the text a model shows for a type, a field or a slice in the domain's own language
 * while the code stays in another (`[EventModelLabel]` in JasperFx). The producer sends them as `label` on a
 * type, a field and a slice; the canvas shows the label wherever it shows a name, and every key, join and id
 * stays on the names.
 */
describe('labels (event-model labels)', () => {
  it('shows a type by its label, else by its name', () => {
    expect(typeLabel({ name: 'StudentEnrolled', label: 'Studierende eingeschrieben' })).toBe('Studierende eingeschrieben')
    expect(typeLabel({ name: 'StudentEnrolled' })).toBe('StudentEnrolled')
    expect(typeLabel({ name: 'StudentEnrolled', label: null })).toBe('StudentEnrolled')
    expect(typeLabel({ name: 'StudentEnrolled', label: '  ' })).toBe('StudentEnrolled')
    expect(typeLabel(null)).toBe('')
  })

  it('shows a slice by its label, else by its name', () => {
    expect(labelledModel().slices!.map(sliceLabelOf)).toEqual([
      'Studierende einschreiben', 'Stundenplan', 'RecordPayment', 'SendWeeklyDigest'
    ])
    expect(sliceLabelOf({ name: 'EnrolStudent', label: ' ' })).toBe('EnrolStudent')
  })

  it('looks up the label of a type and of a field by the short names a specification writes', () => {
    const labels = labelsOf(labelledModel())

    expect(labels.type('EnrolStudent')).toBe('Studierende einschreiben')
    expect(labels.type('CourseOpened')).toBe('Kurs eröffnet') // only an aggregate's applied event names it
    expect(labels.type('SendWeeklyDigest')).toBeUndefined() // unlabelled
    expect(labels.type('SendWelcome')).toBeUndefined() // not in the model

    expect(labels.field('StudentEnrolled', 'EnrolledAt')).toBe('Eingeschrieben am')
    expect(labels.field('StudentEnrolled', 'Seat')).toBeUndefined() // unlabelled field
    expect(labels.field('CourseOpened', 'Seats')).toBeUndefined() // no shape
  })

  it('looks up nothing for a short name two types share, rather than guess which one', () => {
    const one: TypeDescriptor = { name: 'Placed', fullName: 'One.Placed', assemblyName: 'One', label: 'Platziert' }
    const two: TypeDescriptor = { name: 'Placed', fullName: 'Two.Placed', assemblyName: 'Two' }
    const model: EventModelDescriptor = {
      name: 'M',
      slices: [
        {
          name: 'A',
          elements: [
            { id: 'A/Event/One.Placed', kind: 'Event', lane: 'EventStream', label: 'Platziert', type: one },
            { id: 'A/Event/Two.Placed', kind: 'Event', lane: 'EventStream', label: 'Placed', type: two }
          ]
        }
      ],
      shapes: [
        { type: one, fields: [{ name: 'Id', type: { name: 'Guid' }, label: 'Nummer' }] },
        { type: two, fields: [{ name: 'Id', type: { name: 'Guid' } }] }
      ]
    }

    const labels = labelsOf(model)
    expect(labels.type('Placed')).toBeUndefined()
    expect(labels.field('Placed', 'Id')).toBeUndefined()
  })

  it('looks up nothing in a model without labels', () => {
    const labels = labelsOf(enrolmentModel())
    expect(labels.type('EnrolStudent')).toBeUndefined()
    expect(labels.field('StudentEnrolled', 'CourseId')).toBeUndefined()
    expect(labelsOf(null).type('EnrolStudent')).toBeUndefined()
  })
})

describe('field labels (event-model labels)', () => {
  const shapes = labelledModel().shapes!
  const enrolled = shapes.find((s) => s.type.name === 'StudentEnrolled')!.fields!
  const schedule = shapes.find((s) => s.type.name === 'StudentSchedule')!.fields!

  it('names a field by its label in the fields panel, and on the tooltip by its label, then its code', () => {
    expect(enrolled.map(fieldLabel)).toEqual([
      'Kurs: CourseId', 'Studierende: StudentId', 'Eingeschrieben am: DateTimeOffset', 'Seat: Int32'
    ])
    // As a card's tooltip leads with its label: the panel may cut a long label short, the tooltip never does
    expect(fieldTitle(enrolled[0])).toBe('Kurs: CourseId\nCourseId: CourseId')
    // Unlabelled and undescribed: no tooltip, as before
    expect(fieldTitle(enrolled[3])).toBeUndefined()
  })

  it('keeps a description on the tooltip, under the code name when there is a label', () => {
    expect(fieldTitle({ ...enrolled[0], description: 'The course taken.' })).toBe(
      'Kurs: CourseId\nCourseId: CourseId\nThe course taken.'
    )
    expect(fieldTitle({ ...enrolled[3], description: 'The seat number.' })).toBe('The seat number.')
  })

  it('puts the whole of a long label on the tooltip', () => {
    const label = 'Ein sehr langer Name für ein Feld, den der Fachbereich so kennt und niemand kürzen wollte'
    const field = { ...enrolled[0], label }

    expect(fieldLabel(field)).toBe(`${label}: CourseId`)
    expect(fieldTitle(field)!.split('\n')[0]).toBe(`${label}: CourseId`)
  })

  it("shows a field of a labelled type by the type's label", () => {
    expect(
      fieldLabel({ name: 'Witness', type: { name: 'Witness', label: 'Zeuge' }, cardinality: 'Many', optional: true })
    ).toBe('Witness: Zeuge[]?')
  })

  it("shows where a mapped field comes from by its source's labels, and by names without them", () => {
    expect(mappingLabel(labelledModel(), schedule[1].mapping!)).toBe('Studierende eingeschrieben.Kurs')

    const plain = enrolmentModel()
    const mapping = plain.shapes!.find((s) => s.type.name === 'StudentSchedule')!.fields![1].mapping!
    expect(mappingLabel(plain, mapping)).toBe('StudentEnrolled.CourseId')
  })
})

describe('breadcrumbs (event-model labels)', () => {
  it('names the focused slice by its label and still targets it by name', () => {
    const crumbs = breadcrumbFor(labelledModel(), { kind: 'slice', name: 'EnrolStudent' })
    expect(crumbs.map((c) => c.label)).toEqual(['Enrolments', 'Studierende einschreiben'])
    expect(crumbs[1].target).toEqual({ kind: 'slice', name: 'EnrolStudent' })
  })
})

/** jasperfx#1369: the labels of an enum's members, looked up by the type and field a specification value sits in. */
describe('enum member labels (event-model labels)', () => {
  const status: TypeDescriptor = { name: 'Status', fullName: 'A.Status', assemblyName: 'A', memberLabels: { Open: 'Offen' } }
  const model = (extra: TypeDescriptor[] = []): EventModelDescriptor => ({
    name: 'M',
    slices: [],
    shapes: [
      { type: { name: 'Filed', fullName: 'A.Filed', assemblyName: 'A' }, fields: [{ name: 'Status', type: status }, { name: 'Note', type: { name: 'String' } }] },
      ...extra.map((type) => ({ type, fields: [] }))
    ]
  })

  it("looks up a value by the field's enum, matching the field name in any case", () => {
    const labels = labelsOf(model())
    expect(labels.value!('Filed', 'Status', 'Open')).toBe('Offen')
    expect(labels.value!('Filed', 'status', 'Open')).toBe('Offen')
    expect(labels.value!('Filed', 'Status', 'Closed')).toBeUndefined() // unlabelled member
    expect(labels.value!('Filed', 'Note', 'Open')).toBeUndefined() // no enum
    expect(labels.value!('Filed', 'Missing', 'Open')).toBeUndefined() // no such field
    expect(labels.value!('Unknown', 'Status', 'Open')).toBeUndefined() // no shape
    expect(labels.value!('Filed', 'Status', 'constructor')).toBeUndefined() // not an inherited property
  })

  it('looks up nothing for an enum whose short name two types share', () => {
    const other: TypeDescriptor = { name: 'Status', fullName: 'B.Status', assemblyName: 'B' }
    expect(labelsOf(model([other])).value!('Filed', 'Status', 'Open')).toBeUndefined()
  })

  it('looks up nothing in a model without member labels', () => {
    expect(labelsOf(labelledModel()).value!('StudentEnrolled', 'CourseId', 'c-1')).toBeUndefined()
    expect(labelsOf(null).value!('Filed', 'Status', 'Open')).toBeUndefined()
  })
})
