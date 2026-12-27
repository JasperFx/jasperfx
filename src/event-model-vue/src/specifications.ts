import type {
  EventModelSliceDescriptor,
  ExampleValues,
  SpecificationActDescriptor,
  SpecificationBody,
  SpecificationDescriptor,
  SpecificationOutcomeDescriptor
} from './types'
import type { ModelLabels } from './labels'

/**
 * Specification bodies (jasperfx#1300): the example a bound specification states, lowered to the
 * given / when / then lines a slice column shows. Pure, like every other decision this package makes
 * about a model, so a host can print the same lines in a drawer or a tooltip and they agree with the
 * canvas.
 *
 * The lines are display only. A value is the board's own text, a kind this package has no words for is
 * shown by its name, and nothing here decides what a step MEANS — that is Bobcat's job when it writes
 * the spec, and the spec runner's when it runs.
 *
 * A body names types and fields by the code's short names, because a specification is written against the
 * code. Given the model's labels ({@link labelsOf}), the lines show a subject, a stream and the keys of its
 * values by their `[EventModelLabel]` instead, wherever the short name is the model's one type of that name.
 * A value stays as written too, except a value of a field whose type is an enum with labelled members
 * (jasperfx#1369), which shows by its member's label. Tags, routes and refusal reasons stay as written.
 */

/** One line of an example: its keyword, the kind of step it lowers, and the text after the keyword. */
export interface SpecificationStep {
  keyword: 'given' | 'when' | 'then'
  /** The descriptor kind behind the line (`GivenEvent`, `Context`, `Clock`, `ConcurrentEvent`, an act kind, an outcome kind). */
  kind: string
  text: string
}

/** The bound specifications of a slice that carry a body, in binding order. */
export function examplesOf(
  slice: EventModelSliceDescriptor | null | undefined
): (SpecificationDescriptor & { body: SpecificationBody })[] {
  return (slice?.specifications ?? []).filter(
    (s): s is SpecificationDescriptor & { body: SpecificationBody } => !!s.body
  )
}

/** Whether any bound specification of the slice carries a body. */
export function hasExamples(slice: EventModelSliceDescriptor | null | undefined): boolean {
  return examplesOf(slice).length > 0
}

/** The `{Scenario}` half of a spec identity, or the whole identity when it has no separator. */
export function scenarioOf(specification: SpecificationDescriptor): string {
  if (specification.scenario) return specification.scenario
  const index = specification.identity.indexOf('/')
  return index < 0 ? specification.identity : specification.identity.slice(index + 1)
}

/**
 * `{ CourseId: c-1, StudentId: s-1 }`, or nothing when there are no values. The one rule for values. `key`
 * shows a key as the reader should see it, a field's label for instance; the key itself without one. `show`
 * does the same for a value, an enum member's label for instance, and is given the key in code.
 */
export function valuesText(
  values: ExampleValues | null | undefined,
  key: (name: string) => string = (name) => name,
  show: (name: string, value: string) => string = (_, value) => value
): string {
  const entries = Object.entries(values ?? {})
  if (entries.length === 0) return ''
  return ` { ${entries.map(([name, value]) => `${key(name)}: ${show(name, value)}`).join(', ')} }`
}

function rowsText(rows: ExampleValues[] | null | undefined): string {
  const list = rows ?? []
  return list.length === 1 ? '1 row' : `${list.length} rows`
}

/** A type the body names, as the reader sees it: its label when the model has one for the short name. */
function typeText(labels: ModelLabels | undefined, name: string | null | undefined): string {
  if (!name) return ''
  return labels?.type(name) ?? name
}

/** The keys of a type's values, as the reader sees them: the type's field labels where it has them. */
function keysOf(labels: ModelLabels | undefined, type: string | null | undefined): (name: string) => string {
  return (name) => (labels && type ? labels.field(type, name) : undefined) ?? name
}

/** A type's values, as the reader sees them: an enum value by its member's label where it has one (jasperfx#1369). */
function shownOf(labels: ModelLabels | undefined, type: string | null | undefined): (name: string, value: string) => string {
  return (name, value) => (labels && type && typeof value === 'string' ? labels.value?.(type, name, value) : undefined) ?? value
}

/** `valuesText` for the values of `type`, keys and values as the reader sees them. */
function labelledValues(labels: ModelLabels | undefined, type: string | null | undefined, values: ExampleValues | null | undefined): string {
  return valuesText(values, keysOf(labels, type), shownOf(labels, type))
}

/** The text after `when`, by act kind. With the model's `labels`, the subject and its keys go by their labels. */
export function actText(act: SpecificationActDescriptor, labels?: ModelLabels): string {
  const subject = typeText(labels, act.subject)
  const values = labelledValues(labels, act.subject, act.values)
  switch (act.kind) {
    case 'MessageReceived':
      return `${subject}${values} received`
    case 'MessagePublished':
      return `${subject}${values} published`
    case 'HttpRequest':
      return `${act.method ?? ''} ${act.route ?? ''}${act.subject ? ` ${subject}` : ''}${values}`.trim()
    case 'ReadModelQueried':
      return `${subject} queried${values}`
    case 'TimeAdvances':
      return `time advances by ${act.by ?? ''}`.trim()
    case 'ForeignEventReceived':
      return `${subject}${values} arrives from outside`
    case 'ScheduledMessagesExecute':
      return 'scheduled messages execute'
    default:
      return `${act.kind}${subject ? ` ${subject}` : ''}${values}`
  }
}

/** The text after `then`, by outcome kind. With the model's `labels`, the subject, its keys and its stream go by their labels. */
export function outcomeText(outcome: SpecificationOutcomeDescriptor, labels?: ModelLabels): string {
  const subject = typeText(labels, outcome.subject)
  const key = keysOf(labels, outcome.subject)
  const values = labelledValues(labels, outcome.subject, outcome.values)
  switch (outcome.kind) {
    case 'EventEmitted': {
      const ignored = (outcome.ignoredMembers ?? []).length > 0 ? ` ignoring ${outcome.ignoredMembers!.map(key).join(', ')}` : ''
      return `${subject}${values}${outcome.stream ? ` on ${typeText(labels, outcome.stream)}` : ''}${ignored}`
    }
    case 'ReadModel':
      switch (outcome.shape) {
        case 'None':
          return `no ${subject}`
        case 'Rows':
          return `${subject} ${outcome.match === 'Subset' ? 'containing' : 'exactly'} ${rowsText(outcome.rows)}`
        case 'Single':
          return `${subject} exists`
        default:
          return `${subject}${values}`
      }
    case 'Refusal': {
      const mentioned = (outcome.mentioned ?? []).length > 0 ? ` mentioning ${outcome.mentioned!.join(', ')}` : ''
      const kind = outcome.refusalKind && outcome.refusalKind !== 'Refused' ? ` (${outcome.refusalKind})` : ''
      return `refused: ${outcome.reason ?? ''}${kind}${mentioned}`
    }
    case 'MessageCaused':
      return `${subject}${values} ${outcome.scheduled ? 'scheduled' : 'sent'}`
    case 'BoundaryExpectation': {
      const parts = [`boundary ${outcome.query ?? ''}`.trim()]
      if ((outcome.conflicting ?? []).length > 0) parts.push(`conflicts with ${outcome.conflicting!.join(', ')}`)
      if ((outcome.notConflicting ?? []).length > 0) parts.push(`not with ${outcome.notConflicting!.join(', ')}`)
      return parts.join('; ')
    }
    case 'NothingEmitted':
      return 'nothing emitted'
    default:
      return `${outcome.kind}${subject ? ` ${subject}` : ''}${values}`
  }
}

/**
 * The example as given / when / then lines: the context first (tenant, clock, actor), then the prior
 * events and the read models in the body's order, the events another writer saves while the act runs, the one
 * act, and every outcome. With the model's
 * `labels`, the types and fields the lines name go by their labels.
 */
export function stepsOf(body: SpecificationBody | null | undefined, labels?: ModelLabels): SpecificationStep[] {
  if (!body) return []
  const steps: SpecificationStep[] = []

  if (body.tenant) steps.push({ keyword: 'given', kind: 'Tenant', text: `tenant ${body.tenant}` })
  if (body.clock) steps.push({ keyword: 'given', kind: 'Clock', text: `the clock at ${body.clock}` })
  if (body.actor) steps.push({ keyword: 'given', kind: 'Actor', text: `actor ${body.actor}` })

  for (const given of body.givenEvents ?? []) {
    const tags = Object.keys(given.tags ?? {}).length > 0 ? ` tagged${valuesText(given.tags)}` : ''
    const stream = given.stream ? ` on ${typeText(labels, given.stream)}` : ''
    steps.push({
      keyword: 'given',
      kind: 'GivenEvent',
      text: `${typeText(labels, given.event)}${labelledValues(labels, given.event, given.values)}${stream}${tags}`
    })
  }

  for (const context of body.context ?? []) {
    const readModel = typeText(labels, context.readModel)
    steps.push({
      keyword: 'given',
      kind: 'Context',
      text: context.rows
        ? `${readModel} with ${rowsText(context.rows)}`
        : `${readModel}${labelledValues(labels, context.readModel, context.values)}`
    })
  }

  // jasperfx#1547: saved by another writer after the act has read, so it is not a prior event. Bobcat's own words.
  for (const concurrent of body.concurrentEvents ?? []) {
    const tags = Object.keys(concurrent.tags ?? {}).length > 0 ? ` tagged${valuesText(concurrent.tags)}` : ''
    const stream = concurrent.stream ? ` to ${typeText(labels, concurrent.stream)}` : ''
    steps.push({
      keyword: 'given',
      kind: 'ConcurrentEvent',
      text: `while the act runs, a concurrent writer appends ${typeText(labels, concurrent.event)}${labelledValues(labels, concurrent.event, concurrent.values)}${stream}${tags}`
    })
  }

  if (body.act) steps.push({ keyword: 'when', kind: body.act.kind, text: actText(body.act, labels) })

  for (const outcome of body.outcomes ?? []) {
    steps.push({ keyword: 'then', kind: outcome.kind, text: outcomeText(outcome, labels) })
  }

  return steps
}

/**
 * The whole example as text, one line per step, for a tooltip — with the rule and the note when there are
 * any. With the model's `labels`, the steps go by them as {@link stepsOf} says.
 */
export function exampleText(specification: SpecificationDescriptor, labels?: ModelLabels): string {
  const lines = [scenarioOf(specification)]
  const body = specification.body
  if (body?.status && body.status !== 'Normal') lines[0] += ` (${body.status.toLowerCase()})`
  if (body?.rule) lines.push(`Rule: ${body.rule}`)
  for (const step of stepsOf(body, labels)) lines.push(`${step.keyword} ${step.text}`)
  if (body?.note) lines.push(body.note)
  return lines.join('\n')
}
