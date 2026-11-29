import type {
  EventModelSliceDescriptor,
  ExampleValues,
  SpecificationActDescriptor,
  SpecificationBody,
  SpecificationDescriptor,
  SpecificationOutcomeDescriptor
} from './types'

/**
 * Specification bodies (jasperfx#1300): the example a bound specification states, lowered to the
 * given / when / then lines a slice column shows. Pure, like every other decision this package makes
 * about a model, so a host can print the same lines in a drawer or a tooltip and they agree with the
 * canvas.
 *
 * The lines are display only. A value is the board's own text, a kind this package has no words for is
 * shown by its name, and nothing here decides what a step MEANS — that is Bobcat's job when it writes
 * the spec, and the spec runner's when it runs.
 */

/** One line of an example: its keyword, the kind of step it lowers, and the text after the keyword. */
export interface SpecificationStep {
  keyword: 'given' | 'when' | 'then'
  /** The descriptor kind behind the line (`GivenEvent`, `Context`, `Clock`, an act kind, an outcome kind). */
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

/** `{ CourseId: c-1, StudentId: s-1 }`, or nothing when there are no values. The one rule for values. */
export function valuesText(values: ExampleValues | null | undefined): string {
  const entries = Object.entries(values ?? {})
  if (entries.length === 0) return ''
  return ` { ${entries.map(([key, value]) => `${key}: ${value}`).join(', ')} }`
}

function rowsText(rows: ExampleValues[] | null | undefined): string {
  const list = rows ?? []
  return list.length === 1 ? '1 row' : `${list.length} rows`
}

/** The text after `when`, by act kind. */
export function actText(act: SpecificationActDescriptor): string {
  const subject = act.subject ?? ''
  switch (act.kind) {
    case 'MessageReceived':
      return `${subject}${valuesText(act.values)} received`
    case 'MessagePublished':
      return `${subject}${valuesText(act.values)} published`
    case 'HttpRequest':
      return `${act.method ?? ''} ${act.route ?? ''}${act.subject ? ` ${act.subject}` : ''}${valuesText(act.values)}`.trim()
    case 'ReadModelQueried':
      return `${subject} queried${valuesText(act.values)}`
    case 'TimeAdvances':
      return `time advances by ${act.by ?? ''}`.trim()
    case 'ForeignEventReceived':
      return `${subject}${valuesText(act.values)} arrives from outside`
    case 'ScheduledMessagesExecute':
      return 'scheduled messages execute'
    default:
      return `${act.kind}${subject ? ` ${subject}` : ''}${valuesText(act.values)}`
  }
}

/** The text after `then`, by outcome kind. */
export function outcomeText(outcome: SpecificationOutcomeDescriptor): string {
  const subject = outcome.subject ?? ''
  switch (outcome.kind) {
    case 'EventEmitted': {
      const ignored = (outcome.ignoredMembers ?? []).length > 0 ? ` ignoring ${outcome.ignoredMembers!.join(', ')}` : ''
      return `${subject}${valuesText(outcome.values)}${outcome.stream ? ` on ${outcome.stream}` : ''}${ignored}`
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
          return `${subject}${valuesText(outcome.values)}`
      }
    case 'Refusal': {
      const mentioned = (outcome.mentioned ?? []).length > 0 ? ` mentioning ${outcome.mentioned!.join(', ')}` : ''
      const kind = outcome.refusalKind && outcome.refusalKind !== 'Refused' ? ` (${outcome.refusalKind})` : ''
      return `refused: ${outcome.reason ?? ''}${kind}${mentioned}`
    }
    case 'MessageCaused':
      return `${subject}${valuesText(outcome.values)} ${outcome.scheduled ? 'scheduled' : 'sent'}`
    case 'BoundaryExpectation': {
      const parts = [`boundary ${outcome.query ?? ''}`.trim()]
      if ((outcome.conflicting ?? []).length > 0) parts.push(`conflicts with ${outcome.conflicting!.join(', ')}`)
      if ((outcome.notConflicting ?? []).length > 0) parts.push(`not with ${outcome.notConflicting!.join(', ')}`)
      return parts.join('; ')
    }
    case 'NothingEmitted':
      return 'nothing emitted'
    default:
      return `${outcome.kind}${subject ? ` ${subject}` : ''}${valuesText(outcome.values)}`
  }
}

/**
 * The example as given / when / then lines: the context first (tenant, clock, actor), then the prior
 * events and the read models in the body's order, the one act, and every outcome.
 */
export function stepsOf(body: SpecificationBody | null | undefined): SpecificationStep[] {
  if (!body) return []
  const steps: SpecificationStep[] = []

  if (body.tenant) steps.push({ keyword: 'given', kind: 'Tenant', text: `tenant ${body.tenant}` })
  if (body.clock) steps.push({ keyword: 'given', kind: 'Clock', text: `the clock at ${body.clock}` })
  if (body.actor) steps.push({ keyword: 'given', kind: 'Actor', text: `actor ${body.actor}` })

  for (const given of body.givenEvents ?? []) {
    const tags = Object.keys(given.tags ?? {}).length > 0 ? ` tagged${valuesText(given.tags)}` : ''
    steps.push({
      keyword: 'given',
      kind: 'GivenEvent',
      text: `${given.event}${valuesText(given.values)}${given.stream ? ` on ${given.stream}` : ''}${tags}`
    })
  }

  for (const context of body.context ?? []) {
    steps.push({
      keyword: 'given',
      kind: 'Context',
      text: context.rows ? `${context.readModel} with ${rowsText(context.rows)}` : `${context.readModel}${valuesText(context.values)}`
    })
  }

  if (body.act) steps.push({ keyword: 'when', kind: body.act.kind, text: actText(body.act) })

  for (const outcome of body.outcomes ?? []) {
    steps.push({ keyword: 'then', kind: outcome.kind, text: outcomeText(outcome) })
  }

  return steps
}

/** The whole example as text, one line per step, for a tooltip — with the rule and the note when there are any. */
export function exampleText(specification: SpecificationDescriptor): string {
  const lines = [scenarioOf(specification)]
  const body = specification.body
  if (body?.status && body.status !== 'Normal') lines[0] += ` (${body.status.toLowerCase()})`
  if (body?.rule) lines.push(`Rule: ${body.rule}`)
  for (const step of stepsOf(body)) lines.push(`${step.keyword} ${step.text}`)
  if (body?.note) lines.push(body.note)
  return lines.join('\n')
}
