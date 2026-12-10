import type { EventModelDescriptor, EventModelElement } from '../types'

/**
 * A two-slice model shaped like what the Bobcat generator will emit from a `.feature` (issue
 * #106): a command slice with a trigger, command, handler, aggregate and two events, and a view
 * slice folding one of those events into a read model.
 */
export function withdrawFundsModel(): EventModelDescriptor {
  return {
    name: 'Banking',
    slices: [
      {
        name: 'WithdrawFunds',
        domain: 'Accounts',
        pattern: 'Command',
        triggerKind: 'Http',
        triggerLabel: 'Teller screen',
        elements: [
          { id: 'WithdrawFunds/Trigger/Teller screen', kind: 'Trigger', lane: 'Wireframe', label: 'Teller screen' },
          { id: 'WithdrawFunds/Command/Bank.WithdrawFunds', kind: 'Command', lane: 'Command', label: 'WithdrawFunds', type: { name: 'WithdrawFunds', fullName: 'Bank.WithdrawFunds' } },
          { id: 'WithdrawFunds/Handler/Bank.AccountHandler', kind: 'Handler', lane: 'Command', label: 'AccountHandler', type: { name: 'AccountHandler', fullName: 'Bank.AccountHandler' } },
          { id: 'WithdrawFunds/Aggregate/Bank.Account', kind: 'Aggregate', lane: 'Command', label: 'Account', type: { name: 'Account', fullName: 'Bank.Account' } },
          { id: 'WithdrawFunds/Event/Bank.FundsWithdrawn', kind: 'Event', lane: 'EventStream', label: 'FundsWithdrawn', type: { name: 'FundsWithdrawn', fullName: 'Bank.FundsWithdrawn' } },
          { id: 'WithdrawFunds/Event/Bank.AccountOverdrawn', kind: 'Event', lane: 'EventStream', label: 'AccountOverdrawn', type: { name: 'AccountOverdrawn', fullName: 'Bank.AccountOverdrawn' } }
        ],
        edges: [
          { fromId: 'WithdrawFunds/Trigger/Teller screen', toId: 'WithdrawFunds/Command/Bank.WithdrawFunds' },
          { fromId: 'WithdrawFunds/Command/Bank.WithdrawFunds', toId: 'WithdrawFunds/Handler/Bank.AccountHandler' },
          { fromId: 'WithdrawFunds/Handler/Bank.AccountHandler', toId: 'WithdrawFunds/Event/Bank.FundsWithdrawn' }
        ],
        specifications: [
          { identity: 'Withdraw Funds/a withdrawal succeeds', feature: 'Withdraw Funds', scenario: 'a withdrawal succeeds' }
        ]
      },
      {
        name: 'AccountBalance',
        domain: 'Accounts',
        pattern: 'View',
        elements: [
          { id: 'AccountBalance/Event/Bank.FundsWithdrawn', kind: 'Event', lane: 'EventStream', label: 'FundsWithdrawn', type: { name: 'FundsWithdrawn', fullName: 'Bank.FundsWithdrawn' } },
          { id: 'AccountBalance/Projection/Bank.BalanceProjection', kind: 'Projection', lane: 'ReadModel', label: 'BalanceProjection', type: { name: 'BalanceProjection', fullName: 'Bank.BalanceProjection' } },
          { id: 'AccountBalance/ReadModel/Bank.Balance', kind: 'ReadModel', lane: 'ReadModel', label: 'Balance', type: { name: 'Balance', fullName: 'Bank.Balance' } }
        ],
        edges: [
          { fromId: 'AccountBalance/Event/Bank.FundsWithdrawn', toId: 'AccountBalance/Projection/Bank.BalanceProjection' }
        ],
        specifications: [{ identity: 'Account Balance/balance reflects a withdrawal' }],
        hotspots: [
          { origin: 'PendingSpecification', text: 'overdraft not specified', specificationIdentity: 'Account Balance/overdraft' }
        ]
      }
    ]
  }
}

/**
 * jasperfx#703 / #704 — a slice as it comes out of a FOUR-SOURCE merge: a Gherkin spec and the C#
 * overlay declared it, Wolverine's chains derived it, and CritterWatch observed it in production.
 *
 * The interesting bit is the disagreement. The code says this slice emits `FundsWithdrawn`;
 * production says it appends `FundsWithdrawn` **and** `AuditRecorded`. Observed is the higher rung
 * so it wins outright — a higher rung REPLACES a list rather than unioning with it — and the
 * dropped claim survives as a `SourceDisagreement` hotspot instead of vanishing.
 *
 * Element shapes match what `EventModelSliceDescriptor.buildGraph` emits: every element carries the
 * effective rung for its role, and each hotspot is projected into a `Hotspot` element whose LABEL
 * is the hotspot's text — which is the only join a viewer has back to the origin.
 */
export function fourSourceModel(): EventModelDescriptor {
  const disagreement =
    'EmittedEvents: Observed claims FundsWithdrawn, AuditRecorded; Derived claims FundsWithdrawn'

  return {
    name: 'Banking',
    slices: [
      {
        name: 'WithdrawFunds',
        domain: 'Accounts',
        pattern: 'Command',
        elements: [
          // Declared — nothing else claims a trigger label.
          { id: 'WithdrawFunds/Trigger/Teller screen', kind: 'Trigger', lane: 'Wireframe', label: 'Teller screen', provenance: 'Declared' },
          { id: 'WithdrawFunds/Hotspot/pending', kind: 'Hotspot', lane: 'Wireframe', label: 'overdraft not specified', provenance: 'Declared' },
          { id: `WithdrawFunds/Hotspot/${disagreement}`, kind: 'Hotspot', lane: 'Wireframe', label: disagreement, provenance: 'Declared' },
          // Derived — read out of the Wolverine chain.
          { id: 'WithdrawFunds/Command/Bank.WithdrawFunds', kind: 'Command', lane: 'Command', label: 'WithdrawFunds', type: { name: 'WithdrawFunds', fullName: 'Bank.WithdrawFunds' }, provenance: 'Derived' },
          { id: 'WithdrawFunds/Handler/Bank.AccountHandler', kind: 'Handler', lane: 'Command', label: 'AccountHandler', type: { name: 'AccountHandler', fullName: 'Bank.AccountHandler' }, provenance: 'Derived' },
          // Observed — production appended both, and that is the claim that won.
          { id: 'WithdrawFunds/Event/Bank.FundsWithdrawn', kind: 'Event', lane: 'EventStream', label: 'FundsWithdrawn', type: { name: 'FundsWithdrawn', fullName: 'Bank.FundsWithdrawn' }, provenance: 'Observed' },
          { id: 'WithdrawFunds/Event/Bank.AuditRecorded', kind: 'Event', lane: 'EventStream', label: 'AuditRecorded', type: { name: 'AuditRecorded', fullName: 'Bank.AuditRecorded' }, provenance: 'Observed' }
        ],
        edges: [],
        hotspots: [
          { origin: 'PendingSpecification', text: 'overdraft not specified', specificationIdentity: 'Account Balance/overdraft' },
          {
            origin: 'SourceDisagreement',
            text: disagreement,
            role: 'EmittedEvents',
            winningClaim: { provenance: 'Observed', value: 'FundsWithdrawn, AuditRecorded' },
            losingClaim: { provenance: 'Derived', value: 'FundsWithdrawn' }
          }
        ]
      }
    ]
  }
}

/**
 * jasperfx#823 — the same two slices, plus the cross-slice `links` the descriptor computes on read
 * and a third slice linked to neither.
 *
 * `WithdrawFunds` emits `FundsWithdrawn`; `AccountBalance` folds it. That is one `EventTriggers`
 * link and therefore a neighbourhood of two, which is what focus (#296) has to fit. `SendWelcome`
 * is the control: it must stay outside the neighbourhood and get dimmed.
 *
 * ⚠️ No producer on the JasperFx this repo pins can emit this document — `Links` arrives in 2.69.
 * It exists so focus-with-neighbourhood is covered at all; `withdrawFundsModel()` is the shape the
 * pin can actually produce, and the degraded path is tested against that.
 */
export function linkedModel(): EventModelDescriptor {
  const model = withdrawFundsModel()
  model.slices!.push({
    name: 'SendWelcome',
    domain: 'Onboarding',
    pattern: 'Automation',
    elements: [
      {
        id: 'SendWelcome/Message/Bank.WelcomeEmail',
        kind: 'Message',
        lane: 'Command',
        label: 'WelcomeEmail',
        type: { name: 'WelcomeEmail', fullName: 'Bank.WelcomeEmail' }
      }
    ],
    edges: []
  })
  model.links = [
    {
      fromSlice: 'WithdrawFunds',
      fromElementId: 'WithdrawFunds/Event/Bank.FundsWithdrawn',
      toSlice: 'AccountBalance',
      toElementId: 'AccountBalance/Event/Bank.FundsWithdrawn',
      kind: 'EventTriggers',
      via: { name: 'FundsWithdrawn', fullName: 'Bank.FundsWithdrawn' }
    }
  ]
  return model
}

/**
 * A model the size of the one that made #296 necessary.
 *
 * The 2026-08-31 review measured CritterWatch's merged fleet model at 106 slices and ~10,000px at
 * the 25% zoom floor. A fixture of the same order is the only honest way to test a feature whose
 * whole justification is that size — `withdrawFundsModel()` fits on a laptop screen at 100%, so it
 * cannot fail any of these cases.
 *
 * Six elements a slice, cycling through four domains, and a chain of links down the declaration
 * order so every slice but the ends has exactly two neighbours.
 */
export function largeModel(sliceCount = 106, aggregateCount = 0): EventModelDescriptor {
  const domains = ['Accounts', 'Payments', 'Onboarding', 'Reporting']
  const slices: EventModelDescriptor['slices'] = []
  const links: NonNullable<EventModelDescriptor['links']> = []
  // #299 — a fleet-sized model whose slices are spread across a handful of streams, which is the
  // only shape that says anything about what the split costs at 106 slices.
  const aggregates = Array.from({ length: aggregateCount }, (_, index) => ({
    name: `Aggregate${index}`,
    fullName: `Bank.Aggregate${index}`
  }))

  for (let index = 0; index < sliceCount; index++) {
    const name = `Slice${String(index).padStart(3, '0')}`
    const aggregate = aggregates.length > 0 ? aggregates[index % aggregates.length] : null
    slices.push({
      name,
      domain: domains[index % domains.length],
      aggregateTypes: aggregate ? [aggregate] : undefined,
      pattern: index % 3 === 0 ? 'View' : 'Command',
      triggerKind: 'Http',
      elements: [
        { id: `${name}/Trigger/screen`, kind: 'Trigger', lane: 'Wireframe', label: `${name}Screen` },
        { id: `${name}/Command/Bank.${name}`, kind: 'Command', lane: 'Command', label: name, type: { name, fullName: `Bank.${name}` } },
        { id: `${name}/Handler/Bank.${name}Handler`, kind: 'Handler', lane: 'Command', label: `${name}Handler` },
        { id: `${name}/Event/Bank.${name}Happened`, kind: 'Event', lane: 'EventStream', label: `${name}Happened` },
        { id: `${name}/Projection/Bank.${name}Projection`, kind: 'Projection', lane: 'ReadModel', label: `${name}Projection` },
        { id: `${name}/ReadModel/Bank.${name}View`, kind: 'ReadModel', lane: 'ReadModel', label: `${name}View` }
      ],
      edges: [
        { fromId: `${name}/Trigger/screen`, toId: `${name}/Command/Bank.${name}` },
        { fromId: `${name}/Command/Bank.${name}`, toId: `${name}/Handler/Bank.${name}Handler` },
        { fromId: `${name}/Handler/Bank.${name}Handler`, toId: `${name}/Event/Bank.${name}Happened` }
      ],
      specifications: index % 5 === 0 ? [{ identity: `${name}/happy path` }] : []
    })

    if (index > 0) {
      const previous = `Slice${String(index - 1).padStart(3, '0')}`
      links.push({
        fromSlice: previous,
        fromElementId: `${previous}/Event/Bank.${previous}Happened`,
        toSlice: name,
        toElementId: `${name}/Command/Bank.${name}`,
        kind: 'EventTriggers',
        via: { name: `${previous}Happened`, fullName: `Bank.${previous}Happened` }
      })
    }
  }

  return {
    name: 'Fleet',
    slices,
    links,
    aggregates: aggregates.map((type) => ({ type, kind: 'WriteAggregate' as const, appliedEvents: [] }))
  }
}

/**
 * bobcat#299 — a model with two aggregate streams, which is the smallest model the stream-row
 * split has anything to say about.
 *
 * Every rule of `streamRowPlan` has a slice here: `WithdrawFunds` and `TopUpWallet` each name one
 * aggregate, `SettleTransfer` names both (and one of its events is in neither aggregate's
 * `appliedEvents`, so it falls back to the first), and `AccountBalance` names none. The published
 * message is the other half of the unlabelled row.
 *
 * `aggregates` carries `appliedEvents` deliberately: without it a multi-aggregate slice can only
 * fall back, and the fallback is exactly the path that must not be the only one tested.
 */
export function twoAggregateModel(): EventModelDescriptor {
  const account = { name: 'Account', fullName: 'Bank.Account' }
  const wallet = { name: 'Wallet', fullName: 'Bank.Wallet' }

  return {
    name: 'Banking',
    aggregates: [
      {
        type: account,
        kind: 'WriteAggregate',
        appliedEvents: [
          { name: 'FundsWithdrawn', fullName: 'Bank.FundsWithdrawn' },
          { name: 'AccountOverdrawn', fullName: 'Bank.AccountOverdrawn' }
        ]
      },
      {
        type: wallet,
        kind: 'WriteAggregate',
        appliedEvents: [{ name: 'WalletToppedUp', fullName: 'Bank.WalletToppedUp' }]
      }
    ],
    slices: [
      {
        name: 'WithdrawFunds',
        domain: 'Accounts',
        pattern: 'Command',
        aggregateTypes: [account],
        elements: [
          { id: 'WithdrawFunds/Command/Bank.WithdrawFunds', kind: 'Command', lane: 'Command', label: 'WithdrawFunds', type: { name: 'WithdrawFunds', fullName: 'Bank.WithdrawFunds' } },
          { id: 'WithdrawFunds/Aggregate/Bank.Account', kind: 'Aggregate', lane: 'Command', label: 'Account', type: account },
          { id: 'WithdrawFunds/Event/Bank.FundsWithdrawn', kind: 'Event', lane: 'EventStream', label: 'FundsWithdrawn', type: { name: 'FundsWithdrawn', fullName: 'Bank.FundsWithdrawn' } },
          { id: 'WithdrawFunds/Event/Bank.AccountOverdrawn', kind: 'Event', lane: 'EventStream', label: 'AccountOverdrawn', type: { name: 'AccountOverdrawn', fullName: 'Bank.AccountOverdrawn' } }
        ],
        edges: [
          { fromId: 'WithdrawFunds/Command/Bank.WithdrawFunds', toId: 'WithdrawFunds/Event/Bank.FundsWithdrawn' }
        ]
      },
      {
        name: 'TopUpWallet',
        domain: 'Wallets',
        pattern: 'Command',
        aggregateTypes: [wallet],
        elements: [
          { id: 'TopUpWallet/Command/Bank.TopUpWallet', kind: 'Command', lane: 'Command', label: 'TopUpWallet', type: { name: 'TopUpWallet', fullName: 'Bank.TopUpWallet' } },
          { id: 'TopUpWallet/Aggregate/Bank.Wallet', kind: 'Aggregate', lane: 'Command', label: 'Wallet', type: wallet },
          { id: 'TopUpWallet/Event/Bank.WalletToppedUp', kind: 'Event', lane: 'EventStream', label: 'WalletToppedUp', type: { name: 'WalletToppedUp', fullName: 'Bank.WalletToppedUp' } },
          { id: 'TopUpWallet/Message/Bank.WalletTopUpNotified', kind: 'Message', lane: 'EventStream', label: 'WalletTopUpNotified', type: { name: 'WalletTopUpNotified', fullName: 'Bank.WalletTopUpNotified' } }
        ],
        edges: []
      },
      {
        name: 'SettleTransfer',
        domain: 'Accounts',
        pattern: 'Command',
        aggregateTypes: [account, wallet],
        elements: [
          { id: 'SettleTransfer/Event/Bank.WalletToppedUp', kind: 'Event', lane: 'EventStream', label: 'WalletToppedUp', type: { name: 'WalletToppedUp', fullName: 'Bank.WalletToppedUp' } },
          { id: 'SettleTransfer/Event/Bank.TransferSettled', kind: 'Event', lane: 'EventStream', label: 'TransferSettled', type: { name: 'TransferSettled', fullName: 'Bank.TransferSettled' } }
        ],
        edges: []
      },
      {
        name: 'AccountBalance',
        domain: 'Accounts',
        pattern: 'View',
        elements: [
          { id: 'AccountBalance/Event/Bank.FundsWithdrawn', kind: 'Event', lane: 'EventStream', label: 'FundsWithdrawn', type: { name: 'FundsWithdrawn', fullName: 'Bank.FundsWithdrawn' } },
          { id: 'AccountBalance/ReadModel/Bank.Balance', kind: 'ReadModel', lane: 'ReadModel', label: 'Balance', type: { name: 'Balance', fullName: 'Bank.Balance' } }
        ],
        edges: [
          { fromId: 'AccountBalance/Event/Bank.FundsWithdrawn', toId: 'AccountBalance/ReadModel/Bank.Balance' }
        ]
      }
    ]
  }
}

/**
 * bobcat#295 — the three-slice model the link router is pinned against: one event with two
 * consumers, which is the case bundling exists for.
 *
 * `OpenAccount` emits `AccountOpened`; `AccountBalance` folds it into a view and `SendWelcome`
 * reacts to it. Both links leave the SAME element, so they share one trunk and one track.
 */
export function linkedThreeSliceModel(): EventModelDescriptor {
  return {
    name: 'Banking',
    slices: [
      {
        name: 'OpenAccount',
        domain: 'Accounts',
        pattern: 'Command',
        elements: [
          { id: 'OpenAccount/Command/Bank.OpenAccount', kind: 'Command', lane: 'Command', label: 'OpenAccount', type: { name: 'OpenAccount', fullName: 'Bank.OpenAccount' } },
          { id: 'OpenAccount/Event/Bank.AccountOpened', kind: 'Event', lane: 'EventStream', label: 'AccountOpened', type: { name: 'AccountOpened', fullName: 'Bank.AccountOpened' } }
        ],
        edges: []
      },
      {
        name: 'AccountBalance',
        domain: 'Accounts',
        pattern: 'View',
        elements: [
          { id: 'AccountBalance/Event/Bank.AccountOpened', kind: 'Event', lane: 'EventStream', label: 'AccountOpened', type: { name: 'AccountOpened', fullName: 'Bank.AccountOpened' } },
          { id: 'AccountBalance/ReadModel/Bank.Balance', kind: 'ReadModel', lane: 'ReadModel', label: 'Balance', type: { name: 'Balance', fullName: 'Bank.Balance' } }
        ],
        edges: []
      },
      {
        name: 'SendWelcome',
        domain: 'Onboarding',
        pattern: 'Automation',
        elements: [
          { id: 'SendWelcome/Command/Bank.SendWelcome', kind: 'Command', lane: 'Command', label: 'SendWelcome', type: { name: 'SendWelcome', fullName: 'Bank.SendWelcome' } }
        ],
        edges: []
      }
    ],
    links: [
      {
        fromSlice: 'OpenAccount',
        fromElementId: 'OpenAccount/Event/Bank.AccountOpened',
        toSlice: 'AccountBalance',
        toElementId: 'AccountBalance/Event/Bank.AccountOpened',
        kind: 'EventTriggers',
        via: { name: 'AccountOpened', fullName: 'Bank.AccountOpened' }
      },
      {
        fromSlice: 'OpenAccount',
        fromElementId: 'OpenAccount/Event/Bank.AccountOpened',
        toSlice: 'SendWelcome',
        toElementId: 'SendWelcome/Command/Bank.SendWelcome',
        kind: 'EventTriggers',
        via: { name: 'AccountOpened', fullName: 'Bank.AccountOpened' }
      }
    ]
  }
}

/**
 * Four slices in two chapters, with the second chapter INTERLEAVED (#298): Onboarding, Onboarding,
 * Swiping, Onboarding. Declaration order is the producer's statement about sequence and the canvas
 * never reorders, so this draws three bands — two of them named Onboarding — rather than two.
 * `Loose` declares no chapter and sits under no band.
 */
export function chapteredModel(): EventModelDescriptor {
  const command = (slice: string, chapter: string | null) => ({
    name: slice,
    domain: 'Dating',
    chapter,
    pattern: 'Command' as const,
    elements: [
      {
        id: `${slice}/Command/App.${slice}`,
        kind: 'Command' as const,
        lane: 'Command' as const,
        label: slice,
        type: { name: slice, fullName: `App.${slice}` }
      }
    ],
    edges: []
  })
  return {
    name: 'K9Crush',
    slices: [
      command('Enroll', 'Onboarding'),
      command('AddDog', 'Onboarding'),
      command('SwipeOnDog', 'Swiping'),
      command('Verify', 'Onboarding'),
      command('Loose', null)
    ]
  }
}

/**
 * jasperfx#1003 — a View slice and the Query slice that reads it, as JasperFx.Events computes them:
 * the query's `readsFrom` is a ReadModel card pointing at its trigger, and a `ReadModelRead` link
 * joins the view's read model to the query's. The third slice is a query that writes — a
 * `PatternViolation` carried on `patternViolations` and drawn as a Hotspot card.
 */
export function queryModel(): EventModelDescriptor {
  return {
    name: 'Banking',
    slices: [
      {
        name: 'AccountSummary',
        pattern: 'View',
        elements: [
          { id: 'AccountSummary/Event/Bank.AccountOpened', kind: 'Event', lane: 'EventStream', label: 'AccountOpened', type: { name: 'AccountOpened', fullName: 'Bank.AccountOpened' } },
          { id: 'AccountSummary/ReadModel/Bank.AccountSummary', kind: 'ReadModel', lane: 'ReadModel', label: 'AccountSummary', type: { name: 'AccountSummary', fullName: 'Bank.AccountSummary' } }
        ],
        edges: [
          { fromId: 'AccountSummary/Event/Bank.AccountOpened', toId: 'AccountSummary/ReadModel/Bank.AccountSummary' }
        ]
      },
      {
        name: 'GET /api/accounts/{id}',
        pattern: 'Query',
        triggerKind: 'Http',
        triggerOrigin: 'GET /api/accounts/{id}',
        elements: [
          { id: 'GET /api/accounts/{id}/Trigger/GET /api/accounts/{id}', kind: 'Trigger', lane: 'Wireframe', label: 'GET /api/accounts/{id}' },
          { id: 'GET /api/accounts/{id}/ReadModel/Bank.AccountSummary', kind: 'ReadModel', lane: 'ReadModel', label: 'AccountSummary', type: { name: 'AccountSummary', fullName: 'Bank.AccountSummary' } }
        ],
        edges: [
          { fromId: 'GET /api/accounts/{id}/ReadModel/Bank.AccountSummary', toId: 'GET /api/accounts/{id}/Trigger/GET /api/accounts/{id}' }
        ]
      },
      {
        name: 'GetStatement',
        pattern: 'Query',
        triggerKind: 'MessageHandler',
        elements: [
          { id: 'GetStatement/Hotspot/EmittedEvents: a Query slice changes no state, but this one claims StatementViewed', kind: 'Hotspot', lane: 'Wireframe', label: 'EmittedEvents: a Query slice changes no state, but this one claims StatementViewed' },
          { id: 'GetStatement/Command/Bank.GetStatement', kind: 'Command', lane: 'Command', label: 'GetStatement', type: { name: 'GetStatement', fullName: 'Bank.GetStatement' } },
          { id: 'GetStatement/Event/Bank.StatementViewed', kind: 'Event', lane: 'EventStream', label: 'StatementViewed', type: { name: 'StatementViewed', fullName: 'Bank.StatementViewed' } }
        ],
        edges: [
          { fromId: 'GetStatement/Command/Bank.GetStatement', toId: 'GetStatement/Event/Bank.StatementViewed' }
        ],
        patternViolations: [
          { origin: 'PatternViolation', text: 'EmittedEvents: a Query slice changes no state, but this one claims StatementViewed', role: 'EmittedEvents' }
        ]
      }
    ],
    links: [
      {
        fromSlice: 'AccountSummary',
        fromElementId: 'AccountSummary/ReadModel/Bank.AccountSummary',
        toSlice: 'GET /api/accounts/{id}',
        toElementId: 'GET /api/accounts/{id}/ReadModel/Bank.AccountSummary',
        kind: 'ReadModelRead',
        via: { name: 'AccountSummary', fullName: 'Bank.AccountSummary' }
      }
    ]
  }
}

/**
 * jasperfx#1297–#1299 — a course-enrolment model carrying the round-two members: a DCB command slice with
 * tags, reads, a boundary query, an untagged projection and refusals; an actor, a screen, a schedule, an
 * external event and descriptions; and field shapes with a mapping and one unanswered question.
 */
export function enrolmentModel(): EventModelDescriptor {
  return {
    name: 'Enrolments',
    tags: [
      { name: 'courseId', type: { name: 'CourseId', fullName: 'School.CourseId', assemblyName: 'School' }, innerType: { name: 'Guid', fullName: 'System.Guid', assemblyName: 'System.Private.CoreLib' } },
      { name: 'studentId', type: { name: 'StudentId', fullName: 'School.StudentId', assemblyName: 'School' } }
    ],
    aggregates: [
      { type: { name: 'CourseEnrolment', fullName: 'School.CourseEnrolment', assemblyName: 'School' }, kind: 'WriteAggregate', appliedEvents: [{ name: 'StudentEnrolled', fullName: 'School.StudentEnrolled', assemblyName: 'School' }, { name: 'CourseOpened', fullName: 'School.CourseOpened', assemblyName: 'School' }] }
    ],
    shapes: [
      { type: { name: 'EnrolStudent', fullName: 'School.EnrolStudent', assemblyName: 'School' }, provenance: 'Declared', fields: [
        { name: 'CourseId', type: { name: 'CourseId', fullName: 'School.CourseId', assemblyName: 'School' }, tag: 'courseId' },
        { name: 'StudentId', type: { name: 'StudentId', fullName: 'School.StudentId', assemblyName: 'School' }, tag: 'studentId' }
      ] },
      { type: { name: 'StudentEnrolled', fullName: 'School.StudentEnrolled', assemblyName: 'School' }, provenance: 'Declared', fields: [
        { name: 'CourseId', type: { name: 'CourseId', fullName: 'School.CourseId', assemblyName: 'School' }, tag: 'courseId' },
        { name: 'StudentId', type: { name: 'StudentId', fullName: 'School.StudentId', assemblyName: 'School' }, tag: 'studentId', pii: true },
        { name: 'EnrolledAt', type: { name: 'DateTimeOffset', fullName: 'System.DateTimeOffset', assemblyName: 'System.Private.CoreLib' }, generated: true },
        { name: 'Seat', type: { name: 'Int32', fullName: 'System.Int32', assemblyName: 'System.Private.CoreLib' } }
      ] },
      { type: { name: 'StudentSchedule', fullName: 'School.StudentSchedule', assemblyName: 'School' }, provenance: 'Declared', fields: [
        { name: 'Id', type: { name: 'StudentId', fullName: 'School.StudentId', assemblyName: 'School' }, identity: true },
        { name: 'Courses', type: { name: 'CourseId', fullName: 'School.CourseId', assemblyName: 'School' }, cardinality: 'Many', mapping: { source: { name: 'StudentEnrolled', fullName: 'School.StudentEnrolled', assemblyName: 'School' }, field: 'CourseId' } }
      ] }
    ],
    incompleteInformation: [
      { origin: 'IncompleteInformation', text: 'StudentEnrolled.Seat comes from neither the command, the aggregate nor a generated value (EnrolStudent, CourseEnrolment). Map it with Field("Seat").From<…>(…), mark it [Generated], or add it to the command', role: 'Fields', sliceName: 'EnrolStudent', field: 'StudentEnrolled.Seat' }
    ],
    slices: [
      {
        name: 'EnrolStudent',
        pattern: 'Command',
        triggerKind: 'Http',
        triggeredBy: 'Human',
        triggerLabel: 'Student clicks Enrol',
        actor: { name: 'Student', requiredRoles: ['student'] },
        screen: 'Course page',
        description: 'A student takes a seat on a course with room left.',
        elementDescriptions: [{ type: { name: 'StudentEnrolled', fullName: 'School.StudentEnrolled', assemblyName: 'School' }, text: 'The seat is taken.' }],
        deciderModel: { name: 'CourseEnrolment', fullName: 'School.CourseEnrolment', assemblyName: 'School' },
        aggregateDeclaration: 'DeciderModel',
        readsFrom: [{ name: 'StudentSchedule', fullName: 'School.StudentSchedule', assemblyName: 'School' }],
        reads: [
          { kind: 'Model', type: { name: 'CourseEnrolment', fullName: 'School.CourseEnrolment', assemblyName: 'School' }, tag: 'courseId', member: 'CourseId' },
          { kind: 'Projection', type: { name: 'StudentSchedule', fullName: 'School.StudentSchedule', assemblyName: 'School' }, tag: 'studentId', member: 'StudentId' }
        ],
        eventTags: [{ event: { name: 'StudentEnrolled', fullName: 'School.StudentEnrolled', assemblyName: 'School' }, tags: ['courseId', 'studentId'] }],
        boundaryQuery: { terms: [
          { tag: 'courseId', member: 'CourseId', eventTypes: [{ name: 'StudentEnrolled', fullName: 'School.StudentEnrolled', assemblyName: 'School' }] },
          { tag: 'studentId', member: 'StudentId', eventTypes: [{ name: 'StudentEnrolled', fullName: 'School.StudentEnrolled', assemblyName: 'School' }] }
        ], isEmpty: false },
        untaggedProjections: [{ name: 'EnrolmentReport', fullName: 'School.EnrolmentReport', assemblyName: 'School' }],
        rejectionReasons: ['Course is full', 'Student already enrolled'],
        elements: [
          { id: 'EnrolStudent/Trigger/Student clicks Enrol', kind: 'Trigger', lane: 'Wireframe', label: 'Student clicks Enrol' },
          { id: 'EnrolStudent/Screen/Course page', kind: 'Screen', lane: 'Wireframe', label: 'Course page' },
          { id: 'EnrolStudent/Command/School.EnrolStudent', kind: 'Command', lane: 'Command', label: 'EnrolStudent', type: { name: 'EnrolStudent', fullName: 'School.EnrolStudent', assemblyName: 'School' } },
          { id: 'EnrolStudent/Event/School.StudentEnrolled', kind: 'Event', lane: 'EventStream', label: 'StudentEnrolled', type: { name: 'StudentEnrolled', fullName: 'School.StudentEnrolled', assemblyName: 'School' }, description: 'The seat is taken.' },
          { id: 'EnrolStudent/Projection/School.EnrolmentReport', kind: 'Projection', lane: 'ReadModel', label: 'EnrolmentReport', type: { name: 'EnrolmentReport', fullName: 'School.EnrolmentReport', assemblyName: 'School' } },
          { id: 'EnrolStudent/ReadModel/School.StudentSchedule', kind: 'ReadModel', lane: 'ReadModel', label: 'StudentSchedule', type: { name: 'StudentSchedule', fullName: 'School.StudentSchedule', assemblyName: 'School' } }
        ],
        edges: [
          { fromId: 'EnrolStudent/Screen/Course page', toId: 'EnrolStudent/Trigger/Student clicks Enrol' },
          { fromId: 'EnrolStudent/Trigger/Student clicks Enrol', toId: 'EnrolStudent/Command/School.EnrolStudent' },
          { fromId: 'EnrolStudent/Command/School.EnrolStudent', toId: 'EnrolStudent/Event/School.StudentEnrolled' }
        ]
      },
      {
        name: 'StudentSchedule',
        pattern: 'View',
        elements: [
          { id: 'StudentSchedule/Event/School.StudentEnrolled', kind: 'Event', lane: 'EventStream', label: 'StudentEnrolled', type: { name: 'StudentEnrolled', fullName: 'School.StudentEnrolled', assemblyName: 'School' } },
          { id: 'StudentSchedule/Event/School.StudentWithdrew', kind: 'Event', lane: 'EventStream', label: 'StudentWithdrew', type: { name: 'StudentWithdrew', fullName: 'School.StudentWithdrew', assemblyName: 'School' } },
          { id: 'StudentSchedule/ReadModel/School.StudentSchedule', kind: 'ReadModel', lane: 'ReadModel', label: 'StudentSchedule', type: { name: 'StudentSchedule', fullName: 'School.StudentSchedule', assemblyName: 'School' } }
        ],
        edges: []
      },
      {
        name: 'RecordPayment',
        pattern: 'Translation',
        triggerKind: 'External',
        externalEvents: [{ event: { name: 'PaymentCaptured', fullName: 'Payments.PaymentCaptured', assemblyName: 'Payments' }, externalSystem: 'Payments' }],
        externalSystems: [{ name: 'Payments', direction: 'Inbound' }],
        elements: [
          { id: 'RecordPayment/ExternalSystem/Payments', kind: 'ExternalSystem', lane: 'Wireframe', label: 'Payments' },
          { id: 'RecordPayment/Event/Payments.PaymentCaptured', kind: 'Event', lane: 'EventStream', label: 'PaymentCaptured', type: { name: 'PaymentCaptured', fullName: 'Payments.PaymentCaptured', assemblyName: 'Payments' } }
        ],
        edges: []
      },
      {
        name: 'SendWeeklyDigest',
        pattern: 'Automation',
        triggerKind: 'JobScheduler',
        schedule: { kind: 'Cron', cron: '0 9 * * MON' },
        elements: [
          { id: 'SendWeeklyDigest/Command/School.SendWeeklyDigest', kind: 'Command', lane: 'Command', label: 'SendWeeklyDigest', type: { name: 'SendWeeklyDigest', fullName: 'School.SendWeeklyDigest', assemblyName: 'School' } }
        ],
        edges: []
      }
    ]
  }
}

/**
 * jasperfx#1300 — the enrolment model with the examples its specifications state: one spec with a body per
 * kind of act and outcome worth drawing, one bound by identity alone, and a view slice with none.
 */
export function examplesModel(): EventModelDescriptor {
  const model = enrolmentModel()
  model.slices![0].specifications = [
    {
      identity: 'Enrol Student/Enrols a student with a seat left',
      resolvedTypes: [{ name: 'EnrolStudent', fullName: 'School.EnrolStudent', assemblyName: 'School' }],
      body: {
        actor: 'Student',
        rule: 'A course has a fixed number of seats',
        givenEvents: [
          { event: 'CourseOpened', values: { CourseId: 'c-1', Seats: '2' }, stream: 'CourseEnrolment', tags: { courseId: 'c-1' } },
          { event: 'StudentEnrolled', values: { CourseId: 'c-1', StudentId: 's-1' } }
        ],
        context: [{ readModel: 'StudentSchedule', values: { Id: 's-2' } }],
        act: { kind: 'HttpRequest', method: 'POST', route: '/courses/{courseId}/enrol', subject: 'EnrolStudent', values: { StudentId: 's-2' }, routeValues: { courseId: 'c-1' } },
        outcomes: [
          { kind: 'EventEmitted', subject: 'StudentEnrolled', values: { CourseId: 'c-1', StudentId: 's-2' }, stream: 'CourseEnrolment', ignoredMembers: ['EnrolledAt'] },
          { kind: 'ReadModel', subject: 'StudentSchedule', shape: 'Rows', match: 'Exact', rows: [{ CourseId: 'c-1' }] },
          { kind: 'MessageCaused', subject: 'SendWelcome', values: { StudentId: 's-2' }, scheduled: true }
        ]
      }
    },
    {
      identity: 'Enrol Student/Refuses a full course',
      body: {
        status: 'Pending',
        givenEvents: [{ event: 'CourseOpened', values: { CourseId: 'c-1', Seats: '0' } }],
        act: { kind: 'MessageReceived', subject: 'EnrolStudent', values: { CourseId: 'c-1', StudentId: 's-2' } },
        outcomes: [
          { kind: 'Refusal', reason: 'Course is full', refusalKind: 'Refused', mentioned: ['c-1'] },
          { kind: 'NothingEmitted' }
        ]
      }
    },
    { identity: 'Enrol Student/Bound by identity alone' }
  ]
  model.slices![1].specifications = [{ identity: 'Student Schedule/Lists the courses' }]
  return model
}

/** The rules of the Example Mapping fixture, so a test names them rather than retyping them. */
export const SEATS_RULE = 'A course has a fixed number of seats'
export const ONCE_RULE = 'A student enrols in a course once'
export const WAITLIST_RULE = 'Waitlisted students cannot enrol'
export const PLACE_QUESTION = 'Does a withdrawn student keep their place?'

/**
 * jasperfx#1307 — the examples model with Example Mapping on the enrolment slice, as JasperFx computes
 * it: two declared rules (one claimed by two specifications, one by none), a rule only a specification
 * claims, a specification that claims no rule, and a question. The `exampleMap`, `ruleHotspots` and the
 * question's `Hotspot` element are what the descriptor writes for those members; nothing here is worked
 * out by the renderer.
 */
export function rulesModel(): EventModelDescriptor {
  const model = examplesModel()
  const slice = model.slices![0]

  slice.rules = [{ text: SEATS_RULE }, { text: ONCE_RULE }]
  // the first claims its rule in its body; the second on the binding, beside a body that names none
  slice.specifications![1].rule = SEATS_RULE
  slice.specifications![1].body!.rule = SEATS_RULE
  slice.specifications!.push({ identity: 'Enrol Student/Refuses a waitlisted student', rule: WAITLIST_RULE })

  slice.exampleMap = {
    rules: [
      {
        text: SEATS_RULE,
        declared: true,
        provenance: 'Declared',
        hasExamples: true,
        specifications: ['Enrol Student/Enrols a student with a seat left', 'Enrol Student/Refuses a full course']
      },
      { text: ONCE_RULE, declared: true, provenance: 'Declared', hasExamples: false, specifications: [] },
      {
        text: WAITLIST_RULE,
        declared: false,
        provenance: 'Specified',
        hasExamples: true,
        specifications: ['Enrol Student/Refuses a waitlisted student']
      }
    ],
    specificationsWithoutRule: ['Enrol Student/Bound by identity alone'],
    questions: [PLACE_QUESTION],
    isEmpty: false,
    isSplitCandidate: false
  }
  slice.ruleHotspots = [
    {
      origin: 'UnclaimedRule',
      text: `The rule '${ONCE_RULE}' has no example: no specification claims it`,
      rule: ONCE_RULE,
      sliceName: 'EnrolStudent'
    },
    {
      origin: 'UndeclaredRule',
      text: `A specification claims the rule '${WAITLIST_RULE}', which the slice does not declare. Declare it with Rule("${WAITLIST_RULE}"), or correct the claim`,
      rule: WAITLIST_RULE,
      specificationIdentity: 'Enrol Student/Refuses a waitlisted student',
      sliceName: 'EnrolStudent'
    }
  ]

  slice.hotspots = [
    { origin: 'Prose', text: 'Fees are out of scope', isQuestion: false },
    { origin: 'Prose', text: PLACE_QUESTION, isQuestion: true }
  ]
  slice.elements!.push(
    { id: 'EnrolStudent/Hotspot/Fees are out of scope', kind: 'Hotspot', lane: 'Wireframe', label: 'Fees are out of scope' },
    { id: `EnrolStudent/Hotspot/${PLACE_QUESTION}`, kind: 'Hotspot', lane: 'Wireframe', label: PLACE_QUESTION }
  )

  return model
}

/**
 * jasperfx#1308 — the withdrawal model with one hint marked as a guess on its command slice, as JasperFx
 * computes it: the marker, its `InferredHint` hotspot, and the `Hotspot` element the descriptor projects
 * the hotspot into.
 */
export const INFERRED_AGAINST = 'Against Account is inferred: a guess, not a decision. Decide it, then delete .Inferred()'

export function inferredHintModel(): EventModelDescriptor {
  const model = withdrawFundsModel()
  const slice = model.slices![0]

  slice.inferredHints = [
    { role: 'AggregateTypes', value: 'Account', type: { name: 'Account', fullName: 'Bank.Account' } }
  ]
  slice.inferredHintHotspots = [
    { origin: 'InferredHint', text: INFERRED_AGAINST, role: 'AggregateTypes', sliceName: 'WithdrawFunds' }
  ]
  slice.elements!.push({
    id: `WithdrawFunds/Hotspot/${INFERRED_AGAINST}`,
    kind: 'Hotspot',
    lane: 'Wireframe',
    label: INFERRED_AGAINST,
    provenance: 'Declared'
  })

  return model
}

/**
 * Event Model labels: the text a model shows for a type or a field in the domain's own language, while the
 * code stays in another one (`[EventModelLabel]` in JasperFx). Stamps a model the way a producer sends it:
 * every copy of a labelled type carries its label, and every card of one shows it. Slice and field labels are
 * the caller's to add, as the producer computes them separately. Names, ids and edges are left alone.
 */
export function withLabels(model: EventModelDescriptor, labels: Record<string, string>): EventModelDescriptor {
  const stamp = (node: unknown): void => {
    if (Array.isArray(node)) {
      node.forEach(stamp)
      return
    }
    if (!node || typeof node !== 'object') return

    const record = node as Record<string, unknown>
    if (typeof record.name === 'string' && typeof record.fullName === 'string' && labels[record.fullName]) {
      record.label = labels[record.fullName]
    }
    for (const value of Object.values(record)) stamp(value)
  }

  stamp(model)
  for (const slice of model.slices ?? []) {
    for (const element of slice.elements ?? []) {
      if (element.type?.label) element.label = element.type.label
    }
  }
  return model
}

/** The labels of {@link labelledModel}'s types, by full name: the enrolment domain in German. */
export const ENROLMENT_LABELS: Record<string, string> = {
  'School.EnrolStudent': 'Studierende einschreiben',
  'School.StudentEnrolled': 'Studierende eingeschrieben',
  'School.StudentSchedule': 'Stundenplan',
  'School.CourseEnrolment': 'Kursbelegung',
  'School.CourseOpened': 'Kurs eröffnet',
  'School.StudentWithdrew': 'Studierende abgemeldet',
  'School.EnrolmentReport': 'Belegungsbericht',
  'Payments.PaymentCaptured': 'Zahlung erfasst'
}

/**
 * {@link examplesModel} with labels, as a producer sends it once the code carries `[EventModelLabel]`: the
 * types above, the fields of the command, the event and the schedule, and the header of each slice named after
 * a labelled command or read model. `SendWeeklyDigest` and `RecordPayment` stay unlabelled, as a model only
 * partly labelled does; the specification bodies still name the code's types and fields.
 */
export function labelledModel(): EventModelDescriptor {
  const model = withLabels(examplesModel(), ENROLMENT_LABELS)

  const fieldLabels: Record<string, string> = {
    'EnrolStudent.CourseId': 'Kurs',
    'EnrolStudent.StudentId': 'Studierende',
    'StudentEnrolled.CourseId': 'Kurs',
    'StudentEnrolled.StudentId': 'Studierende',
    'StudentEnrolled.EnrolledAt': 'Eingeschrieben am',
    'StudentSchedule.Courses': 'Kurse'
  }
  for (const shape of model.shapes ?? []) {
    for (const field of shape.fields ?? []) {
      const label = fieldLabels[`${shape.type.name}.${field.name}`]
      if (label) field.label = label
    }
  }

  model.slices!.find((s) => s.name === 'EnrolStudent')!.label = 'Studierende einschreiben'
  model.slices!.find((s) => s.name === 'StudentSchedule')!.label = 'Stundenplan'
  return model
}

/**
 * A model as an application's own export draws it: the arrows run through the implementation cards, because they
 * are what the code does. A command reaches its event through its handler, which also writes the aggregate and
 * sends a message on to an external system; the events reach the read model through its projection; and both
 * arrows of the query lead into its handler, the request from the trigger and the read from the read model.
 * The message triggers another slice, so the model has one link of each kind that can end on a drawn card.
 */
export const TECHNICAL_QUERY = 'GET /api/courses/{id}'

export function technicalModel(): EventModelDescriptor {
  const type = (name: string) => ({ name, fullName: `School.${name}`, assemblyName: 'School' })
  const element = (slice: string, kind: EventModelElement['kind'], lane: EventModelElement['lane'], name: string): EventModelElement => ({
    id: `${slice}/${kind}/School.${name}`,
    kind,
    lane,
    label: name,
    type: type(name)
  })
  const query = TECHNICAL_QUERY

  return {
    name: 'Courses',
    aggregates: [{ type: type('Course'), kind: 'WriteAggregate', appliedEvents: [type('CourseOpened'), type('CourseCapacityChanged')] }],
    slices: [
      {
        name: 'OpenCourse',
        pattern: 'Command',
        triggerKind: 'Http',
        triggerOrigin: 'POST /api/courses',
        aggregateTypes: [type('Course')],
        handlerType: type('OpenCourseEndpoint'),
        externalSystems: [{ name: 'Mailer', direction: 'Outbound' }],
        elements: [
          { id: 'OpenCourse/Trigger/POST /api/courses', kind: 'Trigger', lane: 'Wireframe', label: 'POST /api/courses' },
          element('OpenCourse', 'Command', 'Command', 'OpenCourse'),
          element('OpenCourse', 'Handler', 'Command', 'OpenCourseEndpoint'),
          element('OpenCourse', 'Aggregate', 'Command', 'Course'),
          element('OpenCourse', 'Event', 'EventStream', 'CourseOpened'),
          element('OpenCourse', 'Message', 'EventStream', 'CourseAnnounced'),
          { id: 'OpenCourse/ExternalSystem/Mailer', kind: 'ExternalSystem', lane: 'Wireframe', label: 'Mailer' }
        ],
        edges: [
          { fromId: 'OpenCourse/Trigger/POST /api/courses', toId: 'OpenCourse/Command/School.OpenCourse' },
          { fromId: 'OpenCourse/Command/School.OpenCourse', toId: 'OpenCourse/Handler/School.OpenCourseEndpoint' },
          { fromId: 'OpenCourse/Handler/School.OpenCourseEndpoint', toId: 'OpenCourse/Aggregate/School.Course' },
          { fromId: 'OpenCourse/Handler/School.OpenCourseEndpoint', toId: 'OpenCourse/Event/School.CourseOpened' },
          { fromId: 'OpenCourse/Handler/School.OpenCourseEndpoint', toId: 'OpenCourse/Message/School.CourseAnnounced' },
          { fromId: 'OpenCourse/Message/School.CourseAnnounced', toId: 'OpenCourse/ExternalSystem/Mailer' }
        ]
      },
      {
        name: 'CourseOverview',
        pattern: 'View',
        elements: [
          element('CourseOverview', 'Event', 'EventStream', 'CourseOpened'),
          element('CourseOverview', 'Event', 'EventStream', 'CourseCapacityChanged'),
          element('CourseOverview', 'Projection', 'ReadModel', 'CourseOverviewProjection'),
          element('CourseOverview', 'ReadModel', 'ReadModel', 'CourseOverview')
        ],
        edges: [
          { fromId: 'CourseOverview/Event/School.CourseOpened', toId: 'CourseOverview/Projection/School.CourseOverviewProjection' },
          { fromId: 'CourseOverview/Event/School.CourseCapacityChanged', toId: 'CourseOverview/Projection/School.CourseOverviewProjection' },
          { fromId: 'CourseOverview/Projection/School.CourseOverviewProjection', toId: 'CourseOverview/ReadModel/School.CourseOverview' }
        ]
      },
      {
        name: query,
        pattern: 'Query',
        triggerKind: 'Http',
        triggerOrigin: query,
        handlerType: type('CourseOverviewEndpoint'),
        readsFrom: [type('CourseOverview')],
        elements: [
          { id: `${query}/Trigger/${query}`, kind: 'Trigger', lane: 'Wireframe', label: query },
          element(query, 'Handler', 'Command', 'CourseOverviewEndpoint'),
          element(query, 'ReadModel', 'ReadModel', 'CourseOverview')
        ],
        edges: [
          { fromId: `${query}/Trigger/${query}`, toId: `${query}/Handler/School.CourseOverviewEndpoint` },
          { fromId: `${query}/ReadModel/School.CourseOverview`, toId: `${query}/Handler/School.CourseOverviewEndpoint` }
        ]
      },
      {
        name: 'NotifyStudents',
        pattern: 'Automation',
        triggerKind: 'MessageHandler',
        elements: [
          element('NotifyStudents', 'Command', 'Command', 'CourseAnnounced'),
          element('NotifyStudents', 'Handler', 'Command', 'NotifyStudentsHandler')
        ],
        edges: [
          { fromId: 'NotifyStudents/Command/School.CourseAnnounced', toId: 'NotifyStudents/Handler/School.NotifyStudentsHandler' }
        ]
      }
    ],
    links: [
      {
        fromSlice: 'OpenCourse',
        fromElementId: 'OpenCourse/Event/School.CourseOpened',
        toSlice: 'CourseOverview',
        toElementId: 'CourseOverview/Event/School.CourseOpened',
        kind: 'EventConsumed',
        via: type('CourseOpened')
      },
      {
        fromSlice: 'OpenCourse',
        fromElementId: 'OpenCourse/Message/School.CourseAnnounced',
        toSlice: 'NotifyStudents',
        toElementId: 'NotifyStudents/Command/School.CourseAnnounced',
        kind: 'MessageTriggers',
        via: type('CourseAnnounced')
      },
      {
        fromSlice: 'CourseOverview',
        fromElementId: 'CourseOverview/ReadModel/School.CourseOverview',
        toSlice: query,
        toElementId: `${query}/ReadModel/School.CourseOverview`,
        kind: 'ReadModelRead',
        via: type('CourseOverview')
      }
    ]
  }
}
