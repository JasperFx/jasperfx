export { default as EventModelView } from './EventModelView.vue'
export {
  layoutEventModel,
  streamRowPlan,
  canvasSize,
  CHAPTER_BAND_HEIGHT,
  EMPTY_LANE_HEIGHT,
  EXAMPLES_HEIGHT,
  COLLAPSED_WIDTH,
  CANVAS_PADDING,
  GUTTER_GAP,
  GUTTER_WIDTH,
  CARD_PADDING_X,
  CARD_PADDING_Y,
  CARD_HEAD_HEIGHT,
  LABEL_FONT_SIZE,
  LABEL_LINE_HEIGHT,
  LABEL_TARGET_LINES,
  MAX_LABEL_LINES
} from './layout'
export {
  actorsOf,
  chaptersOf,
  domainsOf,
  hiddenSliceNames,
  hotspotsOf,
  isEmptyFilter,
  matchesFilter,
  patternsOf
} from './filters'
// jasperfx#1297 — the consistency boundary a command slice's reads imply, resolved against the model.
export { boundaryReadText, consistencyBoundaryFor, eventTagsOf, isDcbSlice, tagsOf } from './boundary'
export type { ConsistencyBoundary, ResolvedBoundaryRead, ResolvedBoundaryTerm } from './boundary'
// The behaviour view: the kinds it draws no card for, and its arrows past them.
export { TECHNICAL_KINDS, bridgedEdges } from './technical'
// jasperfx#1299 — field shapes and the trail a field leaves across a slice.
export { fieldLabel, fieldTitle, fieldTrail, mappingLabel, questionsFor, scheduleLabel, shapeOf, unmatchedFields } from './fields'
export type { FieldTrail } from './fields'
// Event Model labels: a type, a field or a slice in the domain's own language ([EventModelLabel] in JasperFx).
export { isLabelled, labelsOf, sliceLabelOf, typeLabel } from './labels'
export type { ModelLabels } from './labels'
// jasperfx#1300 — the example a bound specification states, as given / when / then lines.
export { actText, exampleText, examplesOf, hasExamples, outcomeText, scenarioOf, stepsOf, valuesText } from './specifications'
export type { SpecificationStep } from './specifications'
// jasperfx#1307 — Example Mapping: a slice's rules with the specifications grouped under the rule each claims.
export {
  claimedRuleOf,
  exampleMapOf,
  hasRules,
  // jasperfx#1308
  inferredHintsOf,
  isSplitCandidate,
  openQuestionsOf,
  ruleGroupsOf,
  ruleHotspotsOf,
  ruleVerdictOf,
  SPLIT_CANDIDATE_RULE_COUNT
} from './rules'
export type { ResolvedExampleMap, RuleGroup, RuleVerdict } from './rules'
export type { SliceFilter } from './filters'
// jasperfx#1084 — a source disagreement as a badge on the disputed card. Exported so a host's legend
// and selection detail key what the canvas actually draws, not the raw hotspot list.
export {
  disagreementElementIds,
  disagreementLines,
  disagreementsOf,
  isDisagreementElement,
  placeDisagreements
} from './disagreements'
export type { DisagreementPlacement, DisagreementPresentation } from './disagreements'
// jasperfx#1438 — a message's delivery guarantee and ordering, as badges on its card.
export {
  badgesFor,
  hasDeliveryBadges,
  inferredKeepsGuarantee,
  inferredKeepsOrdering,
  messageDeliveryFor,
  DELIVERY_GLYPH,
  DELIVERY_TEXT,
  SEQUENTIAL_GLYPH
} from './delivery'
export type { BadgeState, DeliveryBadge, MessageBadges, OrderingBadge } from './delivery'
// issue #296 — navigation. The decisions are pure functions so a host can round-trip a viewport
// through a URL without re-deriving what a focus or a level of detail means.
export {
  breadcrumbFor,
  fitToRect,
  focusedSliceNames,
  lodFor,
  minimapScale,
  minimapWindow,
  neighbourhoodOf,
  rectForSlices,
  scrollForMinimapPoint,
  selectionFromKey,
  selectionToKey,
  sliceOfSelection,
  slicesInChapter,
  slicesInDomain,
  viewportFromQuery,
  viewportToQuery,
  worthMapping,
  LOD_COMPACT_BELOW,
  LOD_OVERVIEW_BELOW,
  MINIMAP_MIN_CANVAS_WIDTH,
  MINIMAP_SCALE
} from './focus'
export type {
  Crumb,
  FocusTarget,
  LevelOfDetail,
  MinimapScale,
  Rect,
  Selection,
  ViewportState
} from './focus'
export { estimateTextWidth, hasRoomForName, MIN_VISIBLE_NAME_CHARS, requiredContentWidth, segmentLabel } from './text'
export { TRIGGER_ICON, TRIGGER_KIND_LABEL, parseRoute } from './icons'
export type {
  EventModelGraph,
  LaidOutChapterBand,
  LaidOutEdge,
  LaidOutLane,
  LaidOutLaneRow,
  LaidOutNode,
  LaidOutSlice,
  LayoutOptions,
  StreamRowPlan
} from './layout'
export { EVENT_MODEL_PALETTE, colorFor, inkFor, DASHED_KINDS, OUTLINED_KINDS, captionFor } from './palette'
// jasperfx#1378 — theming through custom properties, and the dark palette.
export {
  EVENT_MODEL_DARK_PALETTE,
  EVENT_MODEL_THEME_TOKENS,
  UNKNOWN_KIND_COLOR,
  UNKNOWN_KIND_DARK_COLOR,
  darkInkFor,
  kindToken,
  kindColorVar,
  kindInkVar
} from './palette'
export type { EventModelTheme, EventModelThemeToken } from './palette'
export { LANE_ORDER, LANE_LABEL, PROVENANCE_ORDER, PROVENANCE_LABEL } from './types'
export type {
  ActorDescriptor,
  AggregateDescriptor,
  AggregateKind,
  BoundaryQueryDescriptor,
  BoundaryQueryTerm,
  BoundaryReadDescriptor,
  BoundaryReadKind,
  ElementDescription,
  EmittedEventStream,
  EmittedEventTags,
  EventTagDescriptor,
  ExternalEventDescriptor,
  FieldCardinality,
  FieldDescriptor,
  FieldMappingDescriptor,
  ScheduleDescriptor,
  ScheduleKind,
  TypeShapeDescriptor,
  EventModelClaim,
  EventModelDescriptor,
  EventModelEdge,
  EventModelElement,
  EventModelElementKind,
  EventModelLane,
  EventModelLink,
  EventModelLinkKind,
  EventModelProvenance,
  EventModelRole,
  EventModelSliceDescriptor,
  DomainAssignmentDescriptor,
  DomainAssignmentScope,
  ExternalSystemDescriptor,
  ExternalSystemDirection,
  HotspotDescriptor,
  HotspotOrigin,
  PublisherOrigin,
  SlicePattern,
  SpecificationDescriptor,
  // jasperfx#1300
  ContextReadModelDescriptor,
  ExampleValues,
  GivenEventDescriptor,
  SpecificationActDescriptor,
  SpecificationActKind,
  SpecificationBody,
  SpecificationMatchMode,
  SpecificationOutcomeDescriptor,
  SpecificationOutcomeKind,
  SpecificationReadModelShape,
  SpecificationRefusalKind,
  SpecificationStatus,
  // jasperfx#1307
  ExampleMapDescriptor,
  ExampleMapRule,
  RuleDescriptor,
  // jasperfx#1308
  InferredHintDescriptor,
  // jasperfx#1438
  DeliveryGuarantee,
  EndpointDurability,
  MessageDeliveryDescriptor,
  MessageDisagreement,
  MessageEndpointObservation,
  MessageEndpointSide,
  MessageFactSource,
  MessageOrdering,
  TriggerKind,
  TypeDescriptor
} from './types'
