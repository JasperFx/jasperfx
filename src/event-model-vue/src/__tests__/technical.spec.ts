import { describe, expect, it } from 'vitest'
import { TECHNICAL_KINDS, bridgedEdges } from '../technical'
import type { EventModelElement, EventModelSliceDescriptor, SlicePattern, TriggerKind } from '../types'
import { TECHNICAL_QUERY, technicalModel } from './fixtures'

const hidden = new Set(TECHNICAL_KINDS)
const slice = (name: string) => technicalModel().slices!.find((s) => s.name === name)!
const pairs = (s: EventModelSliceDescriptor, kinds: ReadonlySet<EventModelElement['kind']> = hidden) =>
  bridgedEdges(s, kinds).map((edge) => [edge.fromId, edge.toId])

/** A slice from cards named by id, each `id:Kind`, and arrows written `from>to`. */
function sliceOf(cards: string[], arrows: string[], pattern: SlicePattern = 'Command', triggerKind?: TriggerKind) {
  return {
    name: 'S',
    pattern,
    triggerKind,
    elements: cards.map((card) => {
      const [id, kind] = card.split(':') as [string, EventModelElement['kind']]
      return { id, kind, lane: 'Command', label: id }
    }),
    edges: arrows.map((arrow) => {
      const [fromId, toId] = arrow.split('>')
      return { fromId: fromId!, toId: toId! }
    })
  } satisfies EventModelSliceDescriptor
}

describe('the implementation kinds', () => {
  it('are the handler, the aggregate, the message and the projection', () => {
    expect([...TECHNICAL_KINDS].sort()).toEqual(['Aggregate', 'Handler', 'Message', 'Projection'])
  })
})

describe('bridgedEdges — arrows past hidden cards', () => {
  it('gives the descriptor’s arrows unchanged when nothing is hidden', () => {
    const s = slice('OpenCourse')
    expect(bridgedEdges(s, new Set())).toEqual(s.edges)
  })

  it('draws Event → Projection → Read model as Event → Read model, in the descriptor’s order', () => {
    expect(pairs(slice('CourseOverview'))).toEqual([
      ['CourseOverview/Event/School.CourseOpened', 'CourseOverview/ReadModel/School.CourseOverview'],
      ['CourseOverview/Event/School.CourseCapacityChanged', 'CourseOverview/ReadModel/School.CourseOverview']
    ])
  })

  it('draws Command → Handler → Event as Command → Event, and nothing for a path that ends at a hidden card', () => {
    // Handler → Aggregate ends at a hidden card. Handler → Message → Mailer passes two hidden cards and
    // reaches a drawn one, so the command points at the external system it ends up telling.
    expect(pairs(slice('OpenCourse'))).toEqual([
      ['OpenCourse/Trigger/POST /api/courses', 'OpenCourse/Command/School.OpenCourse'],
      ['OpenCourse/Command/School.OpenCourse', 'OpenCourse/Event/School.CourseOpened'],
      ['OpenCourse/Command/School.OpenCourse', 'OpenCourse/ExternalSystem/Mailer']
    ])
  })

  it('draws nothing for an arrow into a hidden card that leads nowhere', () => {
    expect(pairs(slice('NotifyStudents'))).toEqual([])
  })

  it('draws each pair once, though two paths join it', () => {
    const s = sliceOf(['a:Event', 'p:Projection', 'b:ReadModel'], ['a>b', 'a>p', 'p>b'])
    expect(pairs(s)).toEqual([['a', 'b']])
  })

  it('follows a loop among hidden cards only once', () => {
    const s = sliceOf(['a:Command', 'h1:Handler', 'h2:Handler', 'b:Event'], ['a>h1', 'h1>h2', 'h2>h1', 'h2>b'])
    expect(pairs(s)).toEqual([['a', 'b']])
  })

  it('draws nothing for a path that comes back to where it started', () => {
    const s = sliceOf(['a:Command', 'h:Handler'], ['a>h', 'h>a', 'a>a'])
    expect(pairs(s)).toEqual([])
  })

  it('treats an end the slice does not declare as drawn, and leaves it to the layout to drop', () => {
    // A dangling edge is a producer bug; the layout drops an edge to a card it did not place, as it always has.
    const s = sliceOf(['a:Command', 'h:Handler'], ['a>h', 'h>ghost'])
    expect(pairs(s)).toEqual([['a', 'ghost']])
  })
})

describe('bridgedEdges — a query’s hidden handler answers its screen', () => {
  it('draws Trigger → Handler ← Read model as Read model → Trigger', () => {
    const query = TECHNICAL_QUERY
    expect(pairs(slice(query))).toEqual([[`${query}/ReadModel/School.CourseOverview`, `${query}/Trigger/${query}`]])
  })

  it('keeps the request in the implementation view', () => {
    const s = slice(TECHNICAL_QUERY)
    expect(bridgedEdges(s, new Set())).toEqual(s.edges)
  })

  it('answers a named screen that calls the handler itself', () => {
    const s = sliceOf(['screen:Screen', 'h:Handler', 'read:ReadModel'], ['screen>h', 'read>h'], 'Query')
    expect(pairs(s)).toEqual([['read', 'screen']])
  })

  it('answers only in a query: a command slice’s handler answers with the event it appends', () => {
    const s = sliceOf(['t:Trigger', 'h:Handler', 'read:ReadModel'], ['t>h', 'read>h'], 'Command')
    expect(pairs(s)).toEqual([])
  })

  it('answers no external system and no scheduled job, only a screen', () => {
    const system = sliceOf(['x:ExternalSystem', 'h:Handler', 'read:ReadModel'], ['x>h', 'read>h'], 'Query')
    const scheduled = sliceOf(['t:Trigger', 'h:Handler', 'read:ReadModel'], ['t>h', 'read>h'], 'Query', 'JobScheduler')
    expect(pairs(system)).toEqual([])
    expect(pairs(scheduled)).toEqual([])
  })
})
