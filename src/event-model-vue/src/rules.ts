import type {
  EventModelSliceDescriptor,
  ExampleMapDescriptor,
  ExampleMapRule,
  HotspotDescriptor,
  InferredHintDescriptor,
  SpecificationDescriptor
} from './types'

/**
 * Example Mapping on a slice (jasperfx#1307): its rules, the specifications grouped under the rule each
 * claims, and its open questions. Pure, like every other decision this package makes about a model, so a
 * host can print the same grouping in a drawer and agree with the canvas.
 *
 * The grouping itself is computed upstream, on the descriptor's `exampleMap` and `ruleHotspots`, and
 * never here: a rule is matched to a claim by text in one place, and both consoles read the answer. What
 * this module adds is the join back to the specifications (for a body to draw) and to the host's run
 * evidence (for a verdict the descriptor does not hold).
 */

/** How many rules make a slice a candidate for splitting, mirroring `ExampleMapDescriptor.SplitCandidateRuleCount`. */
export const SPLIT_CANDIDATE_RULE_COUNT = 5

/** The rule a specification claims: its own `rule`, else its body's. Null when it claims none. */
export function claimedRuleOf(specification: SpecificationDescriptor | null | undefined): string | null {
  const own = specification?.rule?.trim()
  if (own) return own
  return specification?.body?.rule?.trim() || null
}

/** An example map with every list present, so a reader never guards against a producer that sent none. */
export interface ResolvedExampleMap extends ExampleMapDescriptor {
  rules: ExampleMapRule[]
  specificationsWithoutRule: string[]
  questions: string[]
}

/** The slice's example map as upstream computed it, with every list present. Empty when the producer sent none. */
export function exampleMapOf(slice: EventModelSliceDescriptor | null | undefined): ResolvedExampleMap {
  const map = slice?.exampleMap
  return {
    ...map,
    rules: map?.rules ?? [],
    specificationsWithoutRule: map?.specificationsWithoutRule ?? [],
    questions: map?.questions ?? []
  }
}

/** Whether the slice has any rule, declared or claimed. */
export function hasRules(slice: EventModelSliceDescriptor | null | undefined): boolean {
  return (slice?.exampleMap?.rules ?? []).length > 0
}

/** The slice's Example Mapping questions: its prose hotspots marked `isQuestion`, in order. */
export function openQuestionsOf(slice: EventModelSliceDescriptor | null | undefined): HotspotDescriptor[] {
  return (slice?.hotspots ?? []).filter((h) => h.isQuestion === true)
}

/** The gaps between the slice's rules and the claims on them, as upstream computed them. */
export function ruleHotspotsOf(slice: EventModelSliceDescriptor | null | undefined): HotspotDescriptor[] {
  return slice?.ruleHotspots ?? []
}

/** Whether the slice has enough rules to be worth splitting: upstream's flag, else the same count. */
export function isSplitCandidate(slice: EventModelSliceDescriptor | null | undefined): boolean {
  const map = slice?.exampleMap
  if (!map) return false
  return map.isSplitCandidate ?? (map.rules ?? []).length >= SPLIT_CANDIDATE_RULE_COUNT
}

/**
 * Where a rule stands, from the host's run evidence: `noExamples` when no specification claims it, `done`
 * when every claiming specification passed, `inProgress` when one failed, and null when the evidence
 * does not say (nothing ran, or some have not run yet).
 */
export type RuleVerdict = 'noExamples' | 'done' | 'inProgress'

export function ruleVerdictOf(
  rule: ExampleMapRule,
  outcomes: Record<string, 'passed' | 'failed' | 'notRun'> | null | undefined
): RuleVerdict | null {
  const identities = rule.specifications ?? []
  if (identities.length === 0) return 'noExamples'
  if (!outcomes) return null
  if (identities.some((id) => outcomes[id] === 'failed')) return 'inProgress'
  if (identities.every((id) => outcomes[id] === 'passed')) return 'done'
  return null
}

/** The hints of the slice marked as guesses with `Inferred()` (jasperfx#1308), as the descriptor carries them. */
export function inferredHintsOf(slice: EventModelSliceDescriptor | null | undefined): InferredHintDescriptor[] {
  return slice?.inferredHints ?? []
}

/** One row of the grouping: a rule (null for the specifications claiming none) and the specifications under it. */
export interface RuleGroup {
  /** The rule, or null for the group of specifications that claim no rule. */
  rule: ExampleMapRule | null
  /** The specifications under the rule, in binding order, joined back from their identities. */
  specifications: SpecificationDescriptor[]
  /** The hotspot upstream raised about the rule (`UnclaimedRule` or `UndeclaredRule`), or null. */
  hotspot: HotspotDescriptor | null
}

/**
 * The slice's specifications grouped under the rule each claims: one group per rule in the example map's
 * order, then one with `rule: null` for the specifications that claim none, when there are any. Empty for
 * a slice with no rules, where there is nothing to group by.
 */
export function ruleGroupsOf(slice: EventModelSliceDescriptor | null | undefined): RuleGroup[] {
  if (!hasRules(slice)) return []

  const map = exampleMapOf(slice)
  const byIdentity = new Map((slice?.specifications ?? []).map((s) => [s.identity, s] as const))
  const resolve = (identities: string[] | null | undefined) =>
    (identities ?? []).map((id) => byIdentity.get(id)).filter((s): s is SpecificationDescriptor => !!s)
  const hotspots = ruleHotspotsOf(slice)

  const groups: RuleGroup[] = map.rules.map((rule) => ({
    rule,
    specifications: resolve(rule.specifications),
    hotspot: hotspots.find((h) => h.rule === rule.text) ?? null
  }))

  const loose = resolve(map.specificationsWithoutRule)
  if (loose.length > 0) groups.push({ rule: null, specifications: loose, hotspot: null })

  return groups
}
