import type {
  BoundaryReadKind,
  EventModelDescriptor,
  EventModelElement,
  EventModelSliceDescriptor,
  TypeDescriptor
} from './types'

/**
 * The consistency boundary of one command slice, as the dcb.events per-command table lays it out
 * (jasperfx#1297): what the command reads, the event types each read folds, the tag each read is by,
 * and the query that results.
 *
 * Pure and exported for the same reason `streamRowPlan` is: this is a claim about the MODEL, so a
 * host's drill-down and a test should ask the same function the canvas asks. The slice's own
 * `boundaryQuery` is computed upstream and carries the slice's half — the events it appends under
 * each tag; the events a read model FOLDS live on the model, in `aggregates[].appliedEvents` and the
 * producing View slice's consumed events, which is what this resolves.
 */
export interface ResolvedBoundaryRead {
  kind: BoundaryReadKind
  type: TypeDescriptor
  tag: string
  /** The command member supplying the tag value, or null when bound by convention. */
  member: string | null
  /** The event types the read model folds, as the model knows them. Empty when it cannot say. */
  folded: TypeDescriptor[]
  /**
   * The event types the read declares it selects (jasperfx#1382). Empty when it does not say; when not
   * empty these, not `folded`, go on the read's query term.
   */
  declared: TypeDescriptor[]
  /**
   * The event types the code reads through the read, as a derived source names them (jasperfx#1445). Null when no
   * derived source said, or when it marked them unknown (`unknown`).
   */
  derived: TypeDescriptor[] | null
  /** A derived source could not tell which events the code reads here (jasperfx#1445). */
  unknown: boolean
}

export interface ResolvedBoundaryTerm {
  tag: string
  member: string | null
  /**
   * Every event type the term selects: the slice's own tagged events, then what its reads declare, or
   * for a read that declares nothing, what it folds that can carry the tag (jasperfx#1382).
   */
  eventTypes: TypeDescriptor[]
}

export interface ConsistencyBoundary {
  reads: ResolvedBoundaryRead[]
  query: ResolvedBoundaryTerm[]
  /** Projections the slice declares to be outside the boundary. */
  untagged: TypeDescriptor[]
  /** The ways the command can refuse. */
  refusals: string[]
}

/** Wire identity of a type: full name when sent, else the short name — the same rule `layout.ts` keys on. */
function typeKey(type: TypeDescriptor | null | undefined): string | null {
  return type?.fullName ?? type?.name ?? null
}

/**
 * Whether two descriptors name one type, by the merge's own rule (jasperfx#798): full names when both
 * carry an assembly, short names when either is a declaration.
 */
function sameType(a: TypeDescriptor | null | undefined, b: TypeDescriptor | null | undefined): boolean {
  if (!a || !b) return false
  if (!a.assemblyName || !b.assemblyName) return a.name === b.name
  return (a.fullName ?? a.name) === (b.fullName ?? b.name)
}

/** A slice sits inside a Dynamic Consistency Boundary when it reads anything by tag (jasperfx#1297). */
export function isDcbSlice(slice: EventModelSliceDescriptor | null | undefined): boolean {
  return (slice?.reads ?? []).length > 0
}

/**
 * The tags an event card carries, from its slice's `eventTags` (jasperfx#1297). Matched by type identity,
 * falling back to the label for a producer that omits `type` on the element.
 */
export function tagsOf(slice: EventModelSliceDescriptor, element: EventModelElement): string[] {
  if (element.kind !== 'Event') return []
  for (const entry of slice.eventTags ?? []) {
    if (element.type ? sameType(entry.event, element.type) : entry.event.name === element.label) {
      return entry.tags ?? []
    }
  }
  return []
}

function addType(list: TypeDescriptor[], type: TypeDescriptor) {
  if (!list.some((x) => sameType(x, type))) list.push(type)
}

/** The events the thing a read reads is folded from, as the model knows them. */
function foldedEventsOf(
  descriptor: EventModelDescriptor | null | undefined,
  read: { type: TypeDescriptor; derivedEventTypes?: TypeDescriptor[] | null; derivedEventTypesUnknown?: boolean | null }
): TypeDescriptor[] {
  const found: TypeDescriptor[] = []

  for (const aggregate of descriptor?.aggregates ?? []) {
    if (!sameType(aggregate.type, read.type)) continue
    for (const event of aggregate.appliedEvents ?? []) addType(found, event)
  }

  // jasperfx#1445: what a derived source says the code folds through the read
  if (!read.derivedEventTypesUnknown) {
    for (const event of read.derivedEventTypes ?? []) addType(found, event)
  }

  for (const slice of descriptor?.slices ?? []) {
    const produces =
      (slice.elements ?? []).some(
        (e) => (e.kind === 'ReadModel' || e.kind === 'Projection') && e.type && sameType(e.type, read.type)
      )
    if (!produces) continue
    for (const element of slice.elements ?? []) {
      // The View slice repeats the events it consumes as its own Event cards, which is what links are
      // drawn to — so its event cards are exactly what it folds.
      if (element.kind === 'Event' && element.type) addType(found, element.type)
    }
  }

  return found
}

/**
 * The tags `eventType` carries anywhere in the model (jasperfx#1382): the union of what every slice's
 * `eventTags` reports for it. Empty when no slice reports a tag for it, which says nothing about which
 * tags it carries. `EventModelDescriptor.EventTagsOf` upstream.
 */
export function eventTagsOf(
  descriptor: EventModelDescriptor | null | undefined,
  eventType: TypeDescriptor
): string[] {
  const tags: string[] = []
  for (const slice of descriptor?.slices ?? []) {
    for (const entry of slice.eventTags ?? []) {
      if (!sameType(entry.event, eventType)) continue
      for (const tag of entry.tags ?? []) if (!tags.includes(tag)) tags.push(tag)
    }
  }
  return tags
}

/**
 * The consistency boundary of `slice`, resolved against `descriptor` (jasperfx#1297). Null when the
 * slice reads nothing by tag.
 *
 * The same rules as `EventModelDescriptor.BoundaryQueryFor` upstream (jasperfx#1382): a term keeps only
 * the folded events that carry its tag, an event no slice reports tags for stays on every term, and a
 * read that declares its `eventTypes` contributes exactly those instead of what it folds.
 */
export function consistencyBoundaryFor(
  descriptor: EventModelDescriptor | null | undefined,
  slice: EventModelSliceDescriptor
): ConsistencyBoundary | null {
  if (!isDcbSlice(slice)) return null

  const reads: ResolvedBoundaryRead[] = (slice.reads ?? []).map((read) => ({
    kind: read.kind,
    type: read.type,
    tag: read.tag,
    member: read.member ?? null,
    folded: foldedEventsOf(descriptor, read),
    declared: read.eventTypes ?? [],
    derived: read.derivedEventTypesUnknown ? null : (read.derivedEventTypes ?? null),
    unknown: !!read.derivedEventTypesUnknown
  }))

  const carries = (type: TypeDescriptor, tag: string) => {
    const tags = eventTagsOf(descriptor, type)
    return tags.length === 0 || tags.includes(tag)
  }

  // One term per tag, in declaration order. The upstream `boundaryQuery` carries the slice's own tagged
  // events; recomputed here from `eventTags` so a producer that omitted it still gets a table.
  const query: ResolvedBoundaryTerm[] = []
  for (const read of reads) {
    if (query.some((t) => t.tag === read.tag)) continue

    const eventTypes: TypeDescriptor[] = []
    for (const entry of slice.eventTags ?? []) {
      if ((entry.tags ?? []).includes(read.tag)) addType(eventTypes, entry.event)
    }
    for (const term of slice.boundaryQuery?.terms ?? []) {
      if (term.tag === read.tag) for (const type of term.eventTypes ?? []) addType(eventTypes, type)
    }
    for (const other of reads) {
      if (other.tag !== read.tag) continue
      if (other.declared.length > 0) {
        for (const type of other.declared) addType(eventTypes, type)
      } else {
        for (const type of other.folded) if (carries(type, read.tag)) addType(eventTypes, type)
      }
    }

    query.push({ tag: read.tag, member: read.member, eventTypes })
  }

  return {
    reads,
    query,
    untagged: slice.untaggedProjections ?? [],
    refusals: slice.rejectionReasons ?? []
  }
}

/** The dcb.events rendering of one query term: `{ types: [A, B], tags: [courseId:<CourseId>] }`. */
export function queryTermText(term: ResolvedBoundaryTerm): string {
  const types = term.eventTypes.map((t) => t.name).join(', ')
  const value = term.member ? `command.${term.member}` : '…'
  return `{ types: [${types}], tags: [${term.tag}:${value}] }`
}

/**
 * One read as `describe-event-model` prints it (jasperfx#1445): `RoomAvailability (model) reads [RoomAdded, CheckedOut]
 * by roomNumber` for a narrowed read, `… by roomNumber` for one that is not, and `… folds [...] by roomNumber` when only
 * the code says which events it reads. `BoundaryReadDescriptor.ToString()` upstream.
 */
export function boundaryReadText(read: ResolvedBoundaryRead): string {
  const names = (types: TypeDescriptor[]) => types.map((t) => t.name).join(', ')
  const narrowing =
    read.declared.length > 0 ? ` reads [${names(read.declared)}]` : read.derived ? ` folds [${names(read.derived)}]` : ''
  return `${read.type.name} (${read.kind.toLowerCase()})${narrowing} by ${read.tag}${read.member ? ` from ${read.member}` : ''}`
}

/** Exposed for tests: the identity rule the boundary joins on. */
export const _boundaryInternals = { typeKey, sameType }
