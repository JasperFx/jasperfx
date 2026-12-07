import { describe, it, expect } from 'vitest'
import {
  LANE_ORDER,
  PROVENANCE_ORDER,
  PROVENANCE_LABEL,
  type AggregateKind,
  type EventModelElementKind,
  type EventModelLane,
  type EventModelProvenance,
  type EventModelRole,
  type HotspotOrigin,
  type SlicePattern,
  type TriggerKind,
  type PublisherOrigin,
  type FieldDescriptor,
  type TypeDescriptor,
  type EventModelSliceDescriptor
} from '../types'

/**
 * The header of `types.ts` promises this file exists: these interfaces are a HAND-WRITTEN mirror of
 * a contract that lives in another repo's C#, so nothing but a test stops them drifting. A rename
 * upstream has to fail here rather than silently render a blank lane or an unstyled card.
 *
 * Every list below is transcribed from `JasperFx.Events.EventModeling` at JasperFx.Events 2.56.0.
 * Bumping the pin means re-reading the enums and updating BOTH files together.
 */

/** Exhaustive-by-construction: a missing member is a compile error, an extra one a test failure. */
function members<T extends string>(record: Record<T, true>): string[] {
  return Object.keys(record).sort()
}

describe('the descriptor contract, as of JasperFx.Events 2.56.0', () => {
  it('pins AggregateKind', () => {
    // Stream rows (#299) key on these; a rename upstream would silently put every event of a
    // renamed aggregate on the unlabelled row rather than fail.
    expect(
      members<AggregateKind>({
        WriteAggregate: true, ReadAggregate: true, ConsistentAggregate: true, BoundaryModel: true
      })
    ).toEqual(['BoundaryModel', 'ConsistentAggregate', 'ReadAggregate', 'WriteAggregate'])
  })

  it('pins EventModelElementKind', () => {
    expect(
      members<EventModelElementKind>({
        Trigger: true, Command: true, Handler: true, Aggregate: true, Event: true,
        Message: true, Projection: true, ReadModel: true, ExternalSystem: true, Hotspot: true,
        Screen: true
      })
    ).toEqual([
      'Aggregate', 'Command', 'Event', 'ExternalSystem', 'Handler',
      'Hotspot', 'Message', 'Projection', 'ReadModel', 'Screen', 'Trigger'
    ])
  })

  it('pins EventModelLane, and LANE_ORDER renders top to bottom', () => {
    expect(
      members<EventModelLane>({ Wireframe: true, Command: true, EventStream: true, ReadModel: true })
    ).toEqual(['Command', 'EventStream', 'ReadModel', 'Wireframe'])

    // Rendering order is part of the contract, so it is pinned as a SEQUENCE, not a set.
    expect(LANE_ORDER).toEqual(['Wireframe', 'Command', 'EventStream', 'ReadModel'])
  })

  it('pins SlicePattern and TriggerKind', () => {
    expect(
      members<SlicePattern>({ Command: true, View: true, Automation: true, Translation: true, Query: true })
    ).toEqual(['Automation', 'Command', 'Query', 'Translation', 'View'])

    expect(
      members<TriggerKind>({
        Http: true, Grpc: true, MessageHandler: true, JobScheduler: true, Human: true, External: true
      })
    ).toEqual(['External', 'Grpc', 'Http', 'Human', 'JobScheduler', 'MessageHandler'])
  })

  it('pins HotspotOrigin including the jasperfx#704, #837, #954, #995, #1003, #1297, #1299, #1307 and #1308 additions', () => {
    expect(
      members<HotspotOrigin>({
        PendingSpecification: true,
        Prose: true,
        SourceDisagreement: true,
        ModelCollapse: true,
        SliceCollision: true,
        UnresolvedSpecification: true,
        PatternViolation: true,
        UndeclaredRejection: true,
        IncompleteInformation: true,
        UndeclaredRule: true,
        UnclaimedRule: true,
        InferredHint: true
      })
    ).toEqual([
      'IncompleteInformation', 'InferredHint', 'ModelCollapse', 'PatternViolation', 'PendingSpecification', 'Prose',
      'SliceCollision', 'SourceDisagreement', 'UnclaimedRule', 'UndeclaredRejection', 'UndeclaredRule',
      'UnresolvedSpecification'
    ])
  })

  it('pins the provenance ladder, lowest authority first', () => {
    expect(
      members<EventModelProvenance>({ Declared: true, Specified: true, Derived: true, Observed: true })
    ).toEqual(['Declared', 'Derived', 'Observed', 'Specified'])

    // The ORDER is the contract — higher rung wins, so a reordering here would invert precedence
    // for any consumer that ranks by index. Specified (jasperfx#995) ranks second although the
    // C# enum numbers it 3; on this string wire only the order below says where it sits.
    expect(PROVENANCE_ORDER).toEqual(['Declared', 'Specified', 'Derived', 'Observed'])
    expect(Object.keys(PROVENANCE_LABEL).sort()).toEqual(['Declared', 'Derived', 'Observed', 'Specified'])
  })

  it('pins EventModelRole — a SourceDisagreement hotspot names one of these', () => {
    expect(
      members<EventModelRole>({
        TriggerLabel: true, TriggerType: true, TriggerKind: true, TriggerOrigin: true,
        Pattern: true, CommandType: true, HandlerType: true, AggregateTypes: true,
        EmittedEvents: true, PublishedMessages: true, ProjectionTypes: true, ReadModelTypes: true,
        ExternalSystems: true, Hotspots: true, Specifications: true, Domain: true,
        ConsumedEvents: true, ReadsFrom: true, Chapter: true, Origin: true, StartsStream: true,
        AggregateDeclaration: true, DeciderModel: true, ViewProjection: true, AggregateIdentity: true,
        TriggeredBy: true,
        EventTags: true, Reads: true, UntaggedProjections: true, RejectionReasons: true, TagType: true,
        Actor: true, ExternalEvents: true, Schedule: true, Screen: true, Description: true, Fields: true
      })
    ).toEqual([
      'Actor', 'AggregateDeclaration', 'AggregateIdentity', 'AggregateTypes', 'Chapter', 'CommandType',
      'ConsumedEvents', 'DeciderModel', 'Description', 'Domain', 'EmittedEvents', 'EventTags',
      'ExternalEvents', 'ExternalSystems', 'Fields', 'HandlerType', 'Hotspots', 'Origin', 'Pattern',
      'ProjectionTypes', 'PublishedMessages', 'ReadModelTypes', 'Reads', 'ReadsFrom', 'RejectionReasons',
      'Schedule', 'Screen', 'Specifications', 'StartsStream', 'TagType', 'TriggerKind', 'TriggerLabel',
      'TriggerOrigin', 'TriggerType', 'TriggeredBy', 'UntaggedProjections', 'ViewProjection'
    ])
  })

  it('declares the slice and origin members consumers read (jasperfx#1007)', () => {
    // A compile-time check as much as a runtime one: each member below has to exist on the exported
    // types, or vue-tsc fails the build.
    const origin: PublisherOrigin = {
      httpMethod: 'GET',
      httpRoute: '/api/orders/{id}',
      httpRouteName: 'GetOrder',
      label: 'GET /api/orders/{id}'
    }
    const slice: EventModelSliceDescriptor = {
      name: 'GetOrder',
      pattern: 'Query',
      triggerKind: 'Http',
      triggeredBy: 'Human',
      triggerOrigin: origin,
      handlerType: { name: 'GetOrderEndpoint', fullName: 'Orders.GetOrderEndpoint' },
      handlerMethod: 'Get',
      readsFrom: [{ name: 'OrderSummary' }]
    }

    expect((slice.triggerOrigin as PublisherOrigin).httpRouteName).toBe('GetOrder')
    expect(slice.readsFrom!.map((x) => x.name)).toEqual(['OrderSummary'])
    expect(slice.triggeredBy).toBe('Human')
    expect(slice.handlerMethod).toBe('Get')
  })

  it('declares the labels a producer sends for types, fields and slices (event-model labels)', () => {
    // Compile-time first: vue-tsc fails the build when one of these members is missing. Each is optional
    // and nullable, because a producer without labels, or below the JasperFx release that added them,
    // sends none.
    const type: TypeDescriptor = { name: 'ClaimReported', fullName: 'Claims.ClaimReported', label: 'Schaden gemeldet' }
    const field: FieldDescriptor = { name: 'ClaimId', type: { name: 'Guid' }, label: 'Schadennummer' }
    const slice: EventModelSliceDescriptor = { name: 'ReportClaim', label: 'Schaden melden' }
    const unlabelled: TypeDescriptor = { name: 'Claim', label: null }

    expect([type.label, field.label, slice.label, unlabelled.label]).toEqual([
      'Schaden gemeldet', 'Schadennummer', 'Schaden melden', null
    ])
  })
})
