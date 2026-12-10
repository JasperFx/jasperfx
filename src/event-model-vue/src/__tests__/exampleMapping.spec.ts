import { mount } from '@vue/test-utils'
import { describe, expect, it } from 'vitest'
import EventModelView from '../EventModelView.vue'
import { hotspotsOf, hiddenSliceNames } from '../filters'
import { EXAMPLES_HEIGHT, layoutEventModel } from '../layout'
import {
  claimedRuleOf,
  exampleMapOf,
  hasRules,
  isSplitCandidate,
  openQuestionsOf,
  ruleGroupsOf,
  ruleHotspotsOf,
  ruleVerdictOf,
  SPLIT_CANDIDATE_RULE_COUNT
} from '../rules'
import type { EventModelDescriptor, EventModelGraphSnapshot } from './exampleMapping.helpers'
import { geometryOf } from './exampleMapping.helpers'
import {
  enrolmentModel,
  examplesModel,
  ONCE_RULE,
  PLACE_QUESTION,
  rulesModel,
  SEATS_RULE,
  WAITLIST_RULE,
  withdrawFundsModel
} from './fixtures'

/**
 * jasperfx#1307 — Example Mapping on the canvas: a slice's rules with the specifications grouped under the
 * rule each claims, a question as the red card, and a model with neither drawn exactly as 0.19.0 drew it.
 */
describe('rules and questions (jasperfx#1307)', () => {
  const enrol = (model: EventModelDescriptor = rulesModel()) => model.slices![0]

  describe('the grouping', () => {
    it('reads the rule a specification claims off the binding first, then the body', () => {
      expect(claimedRuleOf({ identity: 'a/b', rule: ' On the binding ' })).toBe('On the binding')
      expect(claimedRuleOf({ identity: 'a/b', body: { rule: 'In the body' } })).toBe('In the body')
      expect(claimedRuleOf({ identity: 'a/b', rule: 'Binding', body: { rule: 'Body' } })).toBe('Binding')
      expect(claimedRuleOf({ identity: 'a/b', rule: '  ', body: {} })).toBeNull()
      expect(claimedRuleOf({ identity: 'a/b' })).toBeNull()
      expect(claimedRuleOf(null)).toBeNull()
    })

    it('takes the example map from the descriptor, and is empty where the producer sent none', () => {
      const map = exampleMapOf(enrol())
      expect(map.rules.map((r) => r.text)).toEqual([SEATS_RULE, ONCE_RULE, WAITLIST_RULE])
      expect(map.specificationsWithoutRule).toEqual(['Enrol Student/Bound by identity alone'])
      expect(map.questions).toEqual([PLACE_QUESTION])

      // a 3.18 producer: specifications that name a rule in their body, and no map. Nothing is worked out here.
      const older = exampleMapOf(enrol(examplesModel()))
      expect(older).toEqual({ rules: [], specificationsWithoutRule: [], questions: [] })
      expect(hasRules(enrol(examplesModel()))).toBe(false)
      expect(exampleMapOf(null).rules).toEqual([])
      expect(exampleMapOf({ name: 'x', exampleMap: { rules: null, questions: null } }).questions).toEqual([])
    })

    it('groups the specifications under the rule they claim, with the ones that claim none last', () => {
      const groups = ruleGroupsOf(enrol())

      expect(groups.map((g) => g.rule?.text ?? null)).toEqual([SEATS_RULE, ONCE_RULE, WAITLIST_RULE, null])
      expect(groups.map((g) => g.specifications.map((s) => s.identity))).toEqual([
        ['Enrol Student/Enrols a student with a seat left', 'Enrol Student/Refuses a full course'],
        [],
        ['Enrol Student/Refuses a waitlisted student'],
        ['Enrol Student/Bound by identity alone']
      ])
      // the specifications are the slice's own, bodies and all, so a host prints the same example
      expect(groups[0].specifications[0].body?.act?.kind).toBe('HttpRequest')
      expect(groups.map((g) => g.hotspot?.origin ?? null)).toEqual([null, 'UnclaimedRule', 'UndeclaredRule', null])

      expect(ruleGroupsOf(enrol(examplesModel()))).toEqual([])
      expect(ruleGroupsOf(null)).toEqual([])
    })

    it('leaves out the trailing group when every specification claims a rule', () => {
      const slice = enrol()
      slice.exampleMap!.specificationsWithoutRule = []
      expect(ruleGroupsOf(slice).map((g) => g.rule?.text ?? null)).toEqual([SEATS_RULE, ONCE_RULE, WAITLIST_RULE])
    })

    it('reads a rule as done, in progress or without examples from the host’s run evidence, and never guesses', () => {
      const [seats, once] = exampleMapOf(enrol()).rules
      const enrols = 'Enrol Student/Enrols a student with a seat left'
      const refuses = 'Enrol Student/Refuses a full course'

      expect(ruleVerdictOf(once, { [enrols]: 'passed' })).toBe('noExamples')
      expect(ruleVerdictOf(once, null)).toBe('noExamples')
      expect(ruleVerdictOf(seats, { [enrols]: 'passed', [refuses]: 'passed' })).toBe('done')
      expect(ruleVerdictOf(seats, { [enrols]: 'passed', [refuses]: 'failed' })).toBe('inProgress')
      // some of it has not run: neither done nor in progress
      expect(ruleVerdictOf(seats, { [enrols]: 'passed', [refuses]: 'notRun' })).toBeNull()
      expect(ruleVerdictOf(seats, { [enrols]: 'passed' })).toBeNull()
      expect(ruleVerdictOf(seats, undefined)).toBeNull()
    })

    it('finds the questions and the rule hotspots where the descriptor put them', () => {
      expect(openQuestionsOf(enrol()).map((q) => q.text)).toEqual([PLACE_QUESTION])
      expect(ruleHotspotsOf(enrol()).map((h) => `${h.origin}: ${h.rule}`)).toEqual([
        `UnclaimedRule: ${ONCE_RULE}`,
        `UndeclaredRule: ${WAITLIST_RULE}`
      ])
      expect(openQuestionsOf(enrol(examplesModel()))).toEqual([])
      expect(ruleHotspotsOf(enrol(examplesModel()))).toEqual([])

      // a rule hotspot is a hotspot: it counts for the findings filter though it is not a stored one
      expect(hotspotsOf(enrol()).map((h) => h.origin)).toEqual(['Prose', 'Prose', 'UnclaimedRule', 'UndeclaredRule'])
      const ruled = rulesModel()
      ruled.slices![0].hotspots = []
      expect(hiddenSliceNames(ruled, { hotspotsOnly: true }).has('EnrolStudent')).toBe(false)
    })

    it('flags a slice with many rules from the descriptor’s flag, else by the same count', () => {
      expect(SPLIT_CANDIDATE_RULE_COUNT).toBe(5)
      expect(isSplitCandidate(enrol())).toBe(false)

      const flagged = enrol()
      flagged.exampleMap!.isSplitCandidate = true
      expect(isSplitCandidate(flagged)).toBe(true)

      const counted = enrol()
      delete counted.exampleMap!.isSplitCandidate
      expect(isSplitCandidate(counted)).toBe(false)
      counted.exampleMap!.rules = ['one', 'two', 'three', 'four', 'five'].map((text) => ({ text, declared: true }))
      expect(isSplitCandidate(counted)).toBe(true)

      expect(isSplitCandidate(enrol(examplesModel()))).toBe(false)
      expect(isSplitCandidate(null)).toBe(false)
    })
  })

  describe('the layout', () => {
    it('makes the examples room for a slice with rules even when no specification carries a body', () => {
      const model = rulesModel()
      for (const specification of model.slices![0].specifications!) delete specification.body

      const graph = layoutEventModel(model)
      expect(graph.examplesHeight).toBe(EXAMPLES_HEIGHT)
      expect(layoutEventModel(model, { collapsedSlices: new Set(['EnrolStudent']) }).examplesHeight).toBe(0)
      expect(layoutEventModel(model, { hiddenSlices: new Set(['EnrolStudent']) }).examplesHeight).toBe(0)
    })

    it('adds no height for rules beyond the strip the examples already had', () => {
      const withExamples = layoutEventModel(examplesModel())
      const withRules = layoutEventModel(rulesModel())
      expect(withRules.examplesHeight).toBe(withExamples.examplesHeight)
      expect(withRules.lanes.map((l) => l.y)).toEqual(withExamples.lanes.map((l) => l.y))
    })

    it('lays out a model with no rules and no questions exactly as 0.19.0 did', () => {
      for (const fixture of [enrolmentModel, examplesModel, withdrawFundsModel]) {
        // what JasperFx 3.19 writes for a slice nobody gave a rule or a question: every new member, empty
        const current = fixture()
        for (const slice of current.slices ?? []) {
          slice.rules = []
          slice.ruleHotspots = []
          // jasperfx#1308: and no hint marked as a guess
          slice.inferredHints = []
          slice.inferredHintHotspots = []
          slice.exampleMap = {
            rules: [],
            specificationsWithoutRule: (slice.specifications ?? []).map((s) => s.identity),
            questions: [],
            isEmpty: true,
            isSplitCandidate: false
          }
          for (const specification of slice.specifications ?? []) specification.rule = null
          for (const hotspot of slice.hotspots ?? []) hotspot.isQuestion = false
        }

        const before: EventModelGraphSnapshot = geometryOf(layoutEventModel(fixture()))
        expect(geometryOf(layoutEventModel(current))).toEqual(before)
      }
    })

    it('puts a question in the wireframe lane like any other hotspot card', () => {
      const graph = layoutEventModel(rulesModel())
      const card = graph.nodes.find((n) => n.element.label === PLACE_QUESTION)
      expect(card?.element.kind).toBe('Hotspot')
      expect(card?.element.lane).toBe('Wireframe')
    })
  })

  describe('the canvas', () => {
    it('lists the rules in the examples strip, each over the specifications that claim it', () => {
      const wrapper = mount(EventModelView, { props: { descriptor: rulesModel() } })
      const strip = wrapper.find('.em-slice[data-slice="EnrolStudent"] [data-testid="slice-examples"]')

      expect(strip.exists()).toBe(true)
      expect(strip.attributes('data-rules')).toBe('3')
      expect(strip.attributes('style')).toContain(`height: ${EXAMPLES_HEIGHT}px`)

      const rules = strip.findAll('[data-testid="slice-rule"]')
      expect(rules.map((r) => r.find('.em-rule-text').text())).toEqual([SEATS_RULE, ONCE_RULE, WAITLIST_RULE, 'No rule'])
      expect(rules.map((r) => r.attributes('data-rule'))).toEqual([SEATS_RULE, ONCE_RULE, WAITLIST_RULE, undefined])
      expect(rules.map((r) => r.attributes('data-declared'))).toEqual(['true', 'true', 'false', undefined])
      expect(rules.map((r) => r.attributes('data-count'))).toEqual(['2', '0', '1', '1'])

      expect(rules.map((r) => r.findAll('.em-example').map((e) => e.find('.em-example-name').text()))).toEqual([
        ['Enrols a student with a seat left', 'Refuses a full course'],
        [],
        ['Refuses a waitlisted student'],
        ['Bound by identity alone']
      ])

      // an example with a body carries its lines on its tooltip (and in the example panel, specPills.spec.ts); one
      // bound by identity alone is its name
      expect(rules[0].findAll('.em-example')[1].attributes('title')).toContain('then nothing emitted')
      expect(rules[2].findAll('.em-example')[0].attributes('title')).toBe('Refuses a waitlisted student')
      // every example is under a rule or under "No rule", never both and never loose in the strip
      expect(strip.findAll('.em-example')).toHaveLength(4)
      expect(strip.findAll(':scope > .em-example')).toHaveLength(0)
    })

    it('marks the rule the descriptor raised a hotspot about, where the rule is drawn', () => {
      const wrapper = mount(EventModelView, { props: { descriptor: rulesModel() } })
      const rules = wrapper.findAll('.em-slice[data-slice="EnrolStudent"] [data-testid="slice-rule"]')

      expect(rules.map((r) => r.attributes('data-finding'))).toEqual([undefined, 'UnclaimedRule', 'UndeclaredRule', undefined])
      expect(rules[1].attributes('title')).toBe(`The rule '${ONCE_RULE}' has no example: no specification claims it`)
      expect(rules[2].attributes('title')).toContain(`Rule("${WAITLIST_RULE}")`)

      // marked on the rule, not drawn as a sticky: the only hotspot cards are the two stored ones
      expect(wrapper.findAll('.em-card[data-kind="Hotspot"]')).toHaveLength(2)
    })

    it('colours a rule only from the host’s run evidence', () => {
      const quiet = mount(EventModelView, { props: { descriptor: rulesModel() } })
      expect(quiet.findAll('[data-testid="slice-rule"]').map((r) => r.attributes('data-verdict'))).toEqual([
        undefined, 'noExamples', undefined, undefined
      ])

      const judged = mount(EventModelView, {
        props: {
          descriptor: rulesModel(),
          sliceOutcomes: {
            'Enrol Student/Enrols a student with a seat left': 'passed',
            'Enrol Student/Refuses a full course': 'failed',
            'Enrol Student/Refuses a waitlisted student': 'passed'
          }
        }
      })
      const rules = judged.findAll('[data-testid="slice-rule"]')
      expect(rules.map((r) => r.attributes('data-verdict'))).toEqual(['inProgress', 'noExamples', 'done', undefined])
      expect(rules[0].findAll('.em-example').map((e) => e.attributes('data-outcome'))).toEqual(['passed', 'failed'])
      // the slice's own verdict is what it always was
      expect(judged.find('.em-slice[data-slice="EnrolStudent"]').attributes('data-outcome')).toBe('failed')
    })

    it('draws a question as the red card, and a note as the note it always was', () => {
      const wrapper = mount(EventModelView, { props: { descriptor: rulesModel() } })
      const cards = wrapper.findAll('.em-card[data-kind="Hotspot"]')

      expect(cards.map((c) => c.attributes('data-question'))).toEqual([undefined, 'true'])
      expect(cards.map((c) => c.attributes('data-hotspot-origin'))).toEqual(['Prose', 'Prose'])
      expect(cards.map((c) => c.find('.em-hotspot-origin').text())).toEqual(['Note', 'Question'])
      expect(cards[1].find('.em-hotspot-text').text()).toBe(PLACE_QUESTION)
    })

    it('counts a slice’s questions in its header, beside the model’s own', () => {
      const wrapper = mount(EventModelView, { props: { descriptor: rulesModel() } })
      const header = wrapper.find('.em-slice[data-slice="EnrolStudent"] .em-slice-header')

      const badge = header.find('[data-testid="slice-open-questions"]')
      expect(badge.exists()).toBe(true)
      expect(badge.attributes('data-count')).toBe('1')
      expect(badge.text()).toBe('?')
      expect(badge.attributes('title')).toBe(PLACE_QUESTION)

      // the incomplete-information badge (jasperfx#1299) is a different question and is still there
      expect(header.find('[data-testid="slice-questions"]').attributes('data-count')).toBe('1')
      expect(wrapper.find('.em-slice[data-slice="StudentSchedule"] [data-testid="slice-open-questions"]').exists()).toBe(false)

      const two = rulesModel()
      two.slices![0].hotspots!.push({ origin: 'Prose', text: 'Who can lift a hold?', isQuestion: true })
      const twice = mount(EventModelView, { props: { descriptor: two } })
      expect(twice.find('[data-testid="slice-open-questions"]').text()).toBe('?2')
    })

    it('flags a slice with many rules as a split candidate, and only then', () => {
      const few = mount(EventModelView, { props: { descriptor: rulesModel() } })
      expect(few.find('[data-testid="slice-split-candidate"]').exists()).toBe(false)

      const model = rulesModel()
      model.slices![0].exampleMap!.isSplitCandidate = true
      const many = mount(EventModelView, { props: { descriptor: model } })
      const badge = many.find('.em-slice[data-slice="EnrolStudent"] [data-testid="slice-split-candidate"]')
      expect(badge.exists()).toBe(true)
      expect(badge.attributes('data-rules')).toBe('3')
      expect(badge.attributes('title')).toContain('a candidate for splitting')
    })

    it('renders a model with no rules and no questions exactly as before', () => {
      for (const fixture of [enrolmentModel, examplesModel]) {
        const wrapper = mount(EventModelView, { props: { descriptor: fixture() } })
        expect(wrapper.find('[data-testid="slice-rule"]').exists()).toBe(false)
        expect(wrapper.find('[data-testid="slice-open-questions"]').exists()).toBe(false)
        expect(wrapper.find('[data-testid="slice-split-candidate"]').exists()).toBe(false)
        expect(wrapper.find('[data-question]').exists()).toBe(false)
        expect(wrapper.find('[data-rules]').exists()).toBe(false)
      }

      // the 0.19.0 strip: the examples directly in it, no rule around them
      const strip = mount(EventModelView, { props: { descriptor: examplesModel() } }).find('[data-testid="slice-examples"]')
      expect(strip.findAll(':scope > .em-example')).toHaveLength(2)
    })
  })
})
