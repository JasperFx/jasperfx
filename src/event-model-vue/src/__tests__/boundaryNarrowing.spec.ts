import { describe, expect, it } from 'vitest'
import { boundaryReadText, consistencyBoundaryFor } from '../boundary'
import { disagreementsOf, placeDisagreements } from '../disagreements'
import { hotspotsOf } from '../filters'
import type { HotspotDescriptor } from '../types'
import { enrolmentModel } from './fixtures'

/**
 * jasperfx#1445 — a boundary narrowed by event type (`.Of<…>()`), what the code reads through it, and the
 * boundary disagreement between the two.
 */
describe('boundary narrowing (jasperfx#1445)', () => {
  const school = (name: string) => ({ name, fullName: `School.${name}`, assemblyName: 'School' })

  it('renders a read the way describe-event-model prints it', () => {
    const model = enrolmentModel()
    model.slices![0].reads![0] = { ...model.slices![0].reads![0], eventTypes: [school('CourseOpened'), school('StudentEnrolled')] }
    model.slices![0].reads![1] = { ...model.slices![0].reads![1], derivedEventTypes: [school('StudentWithdrew')] }

    const boundary = consistencyBoundaryFor(model, model.slices![0])!
    expect(boundary.reads.map(boundaryReadText)).toEqual([
      'CourseEnrolment (model) reads [CourseOpened, StudentEnrolled] by courseId from CourseId',
      'StudentSchedule (projection) folds [StudentWithdrew] by studentId from StudentId'
    ])
  })

  it('adds what the code folds to an undeclared read, and nothing when the code could not tell', () => {
    const model = enrolmentModel()
    model.slices![0].reads![0] = { ...model.slices![0].reads![0], derivedEventTypes: [school('CourseClosed')] }

    let boundary = consistencyBoundaryFor(model, model.slices![0])!
    expect(boundary.reads[0].derived!.map((t) => t.name)).toEqual(['CourseClosed'])
    expect(boundary.reads[0].folded.map((t) => t.name)).toEqual(['StudentEnrolled', 'CourseOpened', 'CourseClosed'])
    expect(boundary.query[0].eventTypes.map((t) => t.name)).toContain('CourseClosed')

    model.slices![0].reads![0] = { ...model.slices![0].reads![0], derivedEventTypesUnknown: true }
    boundary = consistencyBoundaryFor(model, model.slices![0])!
    expect(boundary.reads[0].unknown).toBe(true)
    expect(boundary.reads[0].derived).toBeNull()
    expect(boundary.reads[0].folded.map((t) => t.name)).toEqual(['StudentEnrolled', 'CourseOpened'])
  })

  it('treats a computed boundary disagreement like any other disagreement', () => {
    const model = enrolmentModel()
    const slice = model.slices![0]
    const disagreement: HotspotDescriptor = {
      origin: 'SourceDisagreement',
      text: 'Boundary of CourseEnrolment by courseId: the code reads CourseClosed, which the declaration does not name. Correct the .Of<…>() or the events the code folds',
      role: 'Reads',
      winningClaim: { provenance: 'Derived', value: '[CourseOpened, CourseClosed]' },
      losingClaim: { provenance: 'Declared', value: '[CourseOpened]' },
      sliceName: slice.name,
      boundaryReadType: 'CourseEnrolment'
    }
    slice.boundaryDisagreements = [disagreement]

    expect(disagreementsOf(slice)).toContainEqual(disagreement)
    expect(hotspotsOf(slice)).toContainEqual(disagreement)
    // Reads has no card of its own, so the badge goes on the slice header
    expect(placeDisagreements(slice).header).toContainEqual(disagreement)

    // A producer that also copied it into the stored hotspots is drawn once
    slice.hotspots = [...(slice.hotspots ?? []), disagreement]
    expect(disagreementsOf(slice).filter((h) => h.text === disagreement.text)).toHaveLength(1)
  })
})
