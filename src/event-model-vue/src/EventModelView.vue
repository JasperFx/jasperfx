<script setup lang="ts">
/**
 * Renders a JasperFx.Events `EventModelDescriptor` as an Event Modeling canvas.
 *
 * Deliberately renders the *descriptor* rather than any producer's private model. CritterWatch's
 * original `EventModelingView.vue` took its runtime `Lifecycle` and transformed it in the
 * component; that made the component unshareable, because the Bobcat console has no Lifecycle
 * and CritterWatch has no Bobcat generator. With jasperfx#687 the descriptor carries `elements`
 * and `edges` as "the rendering contract every viewer can draw from without a second transform",
 * so each producer adapts to the descriptor once and this component stays common.
 *
 * Layout is the pure grid from `layout.ts` — synchronous, no elk, no measurement pass.
 */
import { computed, nextTick, onBeforeUnmount, onMounted, ref, watch } from 'vue'
import {
  CANVAS_PADDING,
  CARD_PADDING_X,
  CARD_PADDING_Y,
  GUTTER_GAP,
  GUTTER_WIDTH,
  canvasSize,
  LABEL_FONT_SIZE,
  LABEL_LINE_HEIGHT,
  MAX_LABEL_LINES,
  layoutEventModel,
  type LaidOutSlice,
  type LayoutOptions
} from './layout'
import EventModelMinimap from './EventModelMinimap.vue'
import {
  breadcrumbFor,
  fitToRect,
  focusedSliceNames,
  lodFor,
  minimapScale,
  rectForSlices,
  scrollForMinimapPoint,
  selectionFromKey,
  selectionToKey,
  sliceOfSelection,
  worthMapping,
  type FocusTarget,
  type Selection,
  type ViewportState
} from './focus'
import { hasRoomForName, segmentLabel } from './text'
import { TRIGGER_ICON, TRIGGER_KIND_LABEL, parseRoute } from './icons'
import { captionFor, kindColorVar, DASHED_KINDS, OUTLINED_KINDS, type EventModelTheme } from './palette'
import { actorsOf, chaptersOf, domainsOf, hiddenSliceNames, hotspotsOf, isEmptyFilter, type SliceFilter } from './filters'
import { consistencyBoundaryFor, isDcbSlice, queryTermText, tagsOf } from './boundary'
import { fieldLabel, fieldTitle, fieldTrail, mappingLabel, questionsFor, scheduleLabel, shapeOf, unmatchedFields } from './fields'
import { isLabelled, labelsOf, sliceLabelOf, typeLabel } from './labels'
import { examplesOf, exampleText, scenarioOf, stepsOf, type SpecificationStep } from './specifications'
import { claimedRuleOf, hasRules, isSplitCandidate, openQuestionsOf, ruleGroupsOf, ruleVerdictOf } from './rules'
import {
  disagreementLines,
  placeDisagreements,
  type DisagreementPlacement,
  type DisagreementPresentation
} from './disagreements'
import { TECHNICAL_KINDS } from './technical'
import { badgesFor, DELIVERY_GLYPH, DELIVERY_TEXT, SEQUENTIAL_GLYPH, type MessageBadges } from './delivery'
import {
  LANE_LABEL,
  PROVENANCE_LABEL,
  type EventModelDescriptor,
  type EventModelElement,
  type EventModelElementKind,
  type EventModelLink,
  type EventModelSliceDescriptor,
  type HotspotDescriptor,
  type SpecificationDescriptor
} from './types'

const props = withDefaults(
  defineProps<{
    descriptor: EventModelDescriptor | null
    /** Slice names to collapse to a placeholder column. */
    /** Keyed by slice NAME (`EventModelSliceDescriptor.name`), not by any synthetic id. */
    collapsedSlices?: ReadonlySet<string>
    /** Outcome per spec identity, from run evidence (issue #107). Colours the slice header. */
    sliceOutcomes?: Record<string, 'passed' | 'failed' | 'notRun'>
    layout?: LayoutOptions
    /**
     * Show the filter bar (issue #194). On by default, and in the shared component rather than in
     * each host's page, so both consoles filter the same model the same way — the argument that
     * has won every other time on this canvas.
     */
    filterable?: boolean
    /**
     * Show the minimap (issue #296). On by default; a host embedding the canvas in a thumbnail
     * has nowhere to put it.
     */
    minimap?: boolean
    /**
     * Where to land on mount — zoom, scroll offsets, focus and selection (issue #296).
     *
     * The package REPORTS the viewport and ACCEPTS one; it never decides where to keep it. The
     * Bobcat console mirrors it into the route query so "CreditWallet, focused" can be pasted into
     * a PR; a host that wants none of that ignores `viewport-change` and passes nothing here.
     */
    initialViewport?: Partial<ViewportState> | null
    /**
     * How a `SourceDisagreement` is drawn (jasperfx#1084). `badge`, the default, marks the disputed
     * card (or the slice header, for a role with no card) with a muted "≠" whose tooltip carries both
     * claims; `sticky` keeps the old separate hotspot card. Findings stay stickies either way.
     */
    disagreementPresentation?: DisagreementPresentation
    /**
     * What a slice header SAYS, when that differs from the slice's name.
     *
     * A slice's `name` is its key everywhere in this package: collapse, outcomes, focus, links. A host
     * drawing several applications on one canvas qualifies the names to keep them unique, since two
     * services may each have a `PlaceOrder`, and then wants the header to read `PlaceOrder` again under
     * a band that names the service. Absent, the header reads the name, exactly as before.
     */
    sliceLabel?: (slice: EventModelSliceDescriptor) => string
    /**
     * Which palette to draw with (jasperfx#1378). Absent, the canvas follows the host: the dark
     * palette when an ancestor carries the `dark` class or `data-theme="dark"`, the light one
     * otherwise. `light` or `dark` pins one whatever the host's root says; `auto` follows the
     * operating system's `prefers-color-scheme`. Every colour is also a `--em-*` custom property a
     * host can set (see the README).
     */
    theme?: EventModelTheme
    /**
     * Draw the implementation: handlers, aggregates, messages and projections, with the consistency tags
     * and boundaries. On by default, which is the canvas exactly as before. Off, the canvas is the
     * behaviour view, an Event Modeling board: screens, commands, events and read models, with the arrows
     * still joining them.
     *
     * The starting view. The reader flips it with the toolbar's Hide/Show implementation button, a
     * viewport a link carried (`initialViewport.technicalDetail`) wins over it, and a change to it later
     * flips the canvas.
     * Reported with the viewport, so a host can keep it as it keeps the rest.
     */
    technicalDetail?: boolean
  }>(),
  {
    descriptor: null,
    collapsedSlices: undefined,
    sliceOutcomes: undefined,
    layout: undefined,
    filterable: true,
    minimap: true,
    initialViewport: null,
    disagreementPresentation: 'badge',
    sliceLabel: undefined,
    theme: undefined,
    technicalDetail: true
  }
)

defineSlots<{
  /**
   * A badge on a card, for a host that has something to say about what the card
   * shows: a reading, an alert. Rendered inside the card, in its bottom-right corner, so it moves and
   * dims with the card. The card is a button, so the content must not be interactive: a click on a
   * badge is a click on its card, which is the page the badge is about. A `title` on the content
   * shows, since the badge takes the pointer. Nothing is drawn where the
   * host renders nothing, so a host that never uses the slot (Bobcat) renders exactly as before.
   */
  'card-badge'?(props: {
    element: EventModelElement
    slice: EventModelSliceDescriptor
    sliceName: string
  }): unknown
}>()

const emit = defineEmits<{
  'element-click': [element: EventModelElement]
  /** The slice header was clicked — the drill-down hook (issue #108). */
  'slice-click': [slice: EventModelSliceDescriptor]
  /** The reader narrowed the canvas. Hosts that want to persist the view can listen. */
  'filter-change': [filter: SliceFilter]
  /** The reader moved, zoomed, focused or selected. The host decides whether to persist it (#296). */
  'viewport-change': [viewport: ViewportState]
}>()

// ------------------------------------------------------------------ filter & collapse (#194)
//
// Zoom is the wrong lever past a certain size and no tuning fixes it: CritterWatch's merged model
// is 106 slices and ~10,000px wide at the 25% zoom floor, and the floor is deliberate — below it
// the labels stop being labels. So the answer is to render fewer slices, not smaller ones.
//
// The state lives here, but the DECISION is a pure function (`hiddenSliceNames`) handed to
// `layoutEventModel` as an option. Layout never learns what a filter is, which is what keeps it a
// pure function of (descriptor, options) and keeps the two viewers' agreement checkable.

const filter = ref<SliceFilter>({})

const availableDomains = computed(() => domainsOf(props.descriptor))
const availableChapters = computed(() => chaptersOf(props.descriptor))
// jasperfx#1298 — the actor lane of a board, as a filter: "everything the Volunteer does".
const availableActors = computed(() => actorsOf(props.descriptor))

function toggleActor(actor: string) {
  const next = new Set(filter.value.actors ?? [])
  if (next.has(actor)) next.delete(actor)
  else next.add(actor)
  updateFilter({ actors: next })
}

const hidden = computed(() => hiddenSliceNames(props.descriptor, filter.value))

const totalSlices = computed(() => (props.descriptor?.slices ?? []).length)
const shownSlices = computed(() => totalSlices.value - hidden.value.size)
const filtering = computed(() => !isEmptyFilter(filter.value))

function updateFilter(patch: Partial<SliceFilter>) {
  filter.value = { ...filter.value, ...patch }
  emit('filter-change', filter.value)
}

function toggleDomain(domain: string) {
  const next = new Set(filter.value.domains ?? [])
  if (next.has(domain)) next.delete(domain)
  else next.add(domain)
  updateFilter({ domains: next })
}

function toggleChapter(chapter: string) {
  const next = new Set(filter.value.chapters ?? [])
  if (next.has(chapter)) next.delete(chapter)
  else next.add(chapter)
  updateFilter({ chapters: next })
}

function clearFilter() {
  filter.value = {}
  emit('filter-change', filter.value)
}

// Collapse is per slice and reader-driven, unioned with whatever the host passed. A chevron in
// the header rather than a click ON the header: the header already opens the drill-down, and
// stealing that click would trade one navigation problem for another.
const collapsedByReader = ref<Set<string>>(new Set())

const effectiveCollapsed = computed(() => {
  const merged = new Set(collapsedByReader.value)
  for (const name of props.collapsedSlices ?? []) merged.add(name)
  return merged
})

function toggleCollapsed(name: string) {
  const next = new Set(collapsedByReader.value)
  if (next.has(name)) next.delete(name)
  else next.add(name)
  collapsedByReader.value = next
}

// ------------------------------------------------- behaviour and implementation views
//
// The behaviour view is an Event Modeling board without the cards that say how the code does it. Like a
// filter, the decision is data handed to the layout (`hiddenKinds`): the layout never learns what
// "implementation" means, and a path through a hidden card is still drawn there, as one edge past it.

/** Whether the implementation's cards, tags and boundaries are drawn. A link's viewport wins over the host's default. */
const technical = ref<boolean>(props.initialViewport?.technicalDetail ?? props.technicalDetail)

/** The kinds the layout draws no card for: the host's own, plus the implementation's in the behaviour view. */
const hiddenKinds = computed<ReadonlySet<EventModelElementKind>>(() => {
  const kinds = new Set<EventModelElementKind>(props.layout?.hiddenKinds ?? [])
  if (!technical.value) for (const kind of TECHNICAL_KINDS) kinds.add(kind)
  return kinds
})

const graph = computed(() =>
  layoutEventModel(props.descriptor, {
    disagreements: props.disagreementPresentation,
    ...props.layout,
    collapsedSlices: effectiveCollapsed.value,
    hiddenSlices: hidden.value,
    hiddenKinds: hiddenKinds.value
  })
)

// jasperfx#1084 — where each drawn slice's disagreements land, computed once per layout rather than
// per card render. Empty when they are drawn as stickies.
const disagreementPlacements = computed(() => {
  const placements = new Map<string, DisagreementPlacement>()
  if (props.disagreementPresentation !== 'badge') return placements
  for (const slice of graph.value.slices) {
    if (!slice.collapsed) placements.set(slice.name, placeDisagreements(slice.descriptor, hiddenKinds.value))
  }
  return placements
})

function cardDisagreements(node: { id: string; sliceName: string }): HotspotDescriptor[] {
  return disagreementPlacements.value.get(node.sliceName)?.byElementId.get(node.id) ?? []
}

function headerDisagreements(sliceName: string): HotspotDescriptor[] {
  return disagreementPlacements.value.get(sliceName)?.header ?? []
}

function badgeTitle(hotspots: readonly HotspotDescriptor[]): string {
  return ['Sources disagree', ...disagreementLines(hotspots)].join('\n')
}

/**
 * #295 — how much of the cross-slice link layer to draw: everything, only what touches the
 * selection, or nothing.
 *
 * Three states rather than a checkbox because the honest answer depends on what the reader is
 * doing. `all` is the board; `selected` is following one thread; `none` is reading the slices
 * themselves, which is what the canvas was before links existed and is still a legitimate view of
 * it.
 */
export type LinkMode = 'all' | 'selected' | 'none'

const linkMode = ref<LinkMode>('all')

/** The links to draw: every one, or only those touching the current selection. */
const visibleLinks = computed(() => {
  if (linkMode.value === 'none') return []
  if (linkMode.value !== 'selected') return graph.value.links

  const slice = sliceOfSelection(selection.value)
  if (!slice) return []
  return graph.value.links.filter((link) => link.fromSlice === slice || link.toSlice === slice)
})

/**
 * Links the selection lights up. Computed from selection rather than from hover: selection changes
 * are rare, so this can ride reactive state, where a hover over one of 400 cards could not.
 */
const litLinks = computed(() => {
  const slice = sliceOfSelection(selection.value)
  if (!slice) return new Set<string>()

  const lit = new Set<string>()
  for (const link of graph.value.links) {
    if (link.fromSlice === slice || link.toSlice === slice) {
      lit.add(`${link.fromElementId}=>${link.toElementId}`)
    }
  }
  return lit
})

/**
 * Edges the selection lights up: the ones touching the selected card, or every edge of a selected slice. A link
 * lights by slice instead (above), because its ends are seldom the card the reader clicked: the slice is what a link
 * connects. With anything selected, the lines that do not light fade, so the lit ones stand out.
 */
const litEdges = computed(() => {
  const picked = selection.value
  const lit = new Set<string>()
  if (!picked) return lit

  const sliceOf = picked.kind === 'slice' ? new Map(graph.value.nodes.map((n) => [n.id, n.sliceName])) : null
  for (const edge of graph.value.edges) {
    const touches = picked.kind === 'element'
      ? edge.fromId === picked.id || edge.toId === picked.id
      : sliceOf!.get(edge.fromId) === picked.name || sliceOf!.get(edge.toId) === picked.name
    if (touches) lit.add(`${edge.fromId}->${edge.toId}`)
  }
  return lit
})

/** The arrowheads a line can end in: the neutral one for an edge, one per link kind, and the lit one. */
const LINK_KINDS: readonly string[] = ['EventTriggers', 'MessageTriggers', 'EventConsumed', 'ReadModelRead']

/** A link's arrowhead: the lit one, its kind's, or the neutral one for a kind this canvas has no colour for. */
function linkMarker(link: EventModelLink) {
  if (litLinks.value.has(`${link.fromElementId}=>${link.toElementId}`)) return 'url(#em-arrow-lit)'
  return LINK_KINDS.includes(link.kind) ? `url(#em-arrow-${link.kind})` : 'url(#em-arrow)'
}

/**
 * The origin chevron an element carries when it is the far end of a link (#295).
 *
 * Event Modeling's own convention is to REPEAT the sticky where it is consumed rather than draw a
 * connector back to where it was produced — and the descriptor already repeats. So the chevron is
 * the local half of the picture: this card says where its input came from, in a slice name, which
 * stays readable at a zoom where a 3,000px arrow does not.
 */
function originOf(nodeId: string): { slice: string; elementId: string } | null {
  for (const link of graph.value.links) {
    if (link.toElementId === nodeId) return { slice: link.fromSlice, elementId: link.fromElementId }
  }
  return null
}

/** all → selected → none → all. One button rather than three, in a toolbar already dense. */
function cycleLinkMode() {
  linkMode.value = linkMode.value === 'all' ? 'selected' : linkMode.value === 'selected' ? 'none' : 'all'
}

/** Pan the origin of a link into view and flash it — what makes cause→effect navigable at 106 slices. */
function jumpToOrigin(nodeId: string) {
  const origin = originOf(nodeId)
  const node = origin ? graph.value.nodes.find((n) => n.id === origin.elementId) : null
  if (!node) return

  selectElement(node)
  scrollNodeIntoView(node)
}

function scrollNodeIntoView(node: { x: number; y: number; width: number; height: number }) {
  const element = viewport.value
  if (!element) return

  const centreX = (node.x + node.width / 2) * zoom.value + CANVAS_PADDING + GUTTER_WIDTH + GUTTER_GAP
  const centreY = (node.y + node.height / 2) * zoom.value + CANVAS_PADDING

  // Assigned, not `scrollTo({ behavior: 'smooth' })`. Smooth scrolling is a no-op wherever the
  // reader has asked for reduced motion — found by driving this in a browser, where the jump
  // selected the origin and then did not move at all — and every other scroll in this component
  // (zoom, pan, focus) already assigns directly for the same reason.
  element.scrollLeft = Math.max(0, centreX - element.clientWidth / 2)
  element.scrollTop = Math.max(0, centreY - element.clientHeight / 2)
}

/**
 * The stream rows to caption and tint (#299): every row of every lane the layout actually split.
 *
 * Flattened across lanes rather than nested under one, because only the `EventStream` lane splits
 * today and a viewer that hard-codes that would have to be edited the day a second lane does.
 */
const streamRows = computed(() =>
  graph.value.lanes.flatMap((lane) => (lane.rows.length > 1 ? lane.rows : []))
)

/**
 * Empty means there is no SLICE to draw, not no card.
 *
 * Node count was the same thing until slices could be collapsed by the reader (issue #194):
 * collapse every slice and the canvas has no nodes, but it has columns, headers and a reason for
 * each — replacing all of that with "No slices to render" tells the reader their model vanished.
 * Filtering everything out genuinely does leave nothing, and still reports empty.
 */
/** The model has no slices at all: nothing to draw, filter or zoom. */
const isEmpty = computed(() => totalSlices.value === 0)
/** The model has slices and the reader's filter hides every one. The controls stay, so the filter can change. */
const noMatch = computed(() => !isEmpty.value && graph.value.slices.length === 0)

// ------------------------------------------------------------------ zoom & pan (bobcat#182)
//
// Stoat is 36 slices and CritterWatch's fleet-wide merged model rendered 121; a canvas that can
// only be read at 100% through a horizontal scrollbar is a canvas nobody reads. Zoom is a CSS
// transform on a wrapper, deliberately NOT a scale factor threaded into `layoutEventModel`:
// layout is a pure function of the descriptor, and letting the viewport change it would put the
// two viewers' agreement at the mercy of how wide someone's window happens to be.

/** Stops, not a continuous ramp — a reader wants to be able to return to a zoom they had. */
const ZOOM_STEPS = [0.25, 0.4, 0.55, 0.7, 0.85, 1, 1.25, 1.5, 2] as const
const MIN_ZOOM = ZOOM_STEPS[0]
const MAX_ZOOM = ZOOM_STEPS[ZOOM_STEPS.length - 1]

const zoom = ref<number>(1)
const viewport = ref<HTMLElement | null>(null)
const panning = ref(false)

const canvas = computed(() => canvasSize(graph.value))
/** The wrapper's own box: a transform does not change layout size, so the scroller needs this. */
const scaledSize = computed(() => ({
  width: Math.round(canvas.value.width * zoom.value),
  height: Math.round(canvas.value.height * zoom.value)
}))

/**
 * Change the zoom and keep the point in the middle of the viewport where it was.
 *
 * `transform-origin` is the top-left, so a bare zoom change anchors there — on a canvas 41,000px
 * wide (CritterWatch's merged model) zooming in while reading slice 80 throws the reader back to
 * slice 1. What someone means by "closer" is closer to *what they are looking at*, so the scroll
 * offset moves with the scale.
 */
function applyZoom(next: number) {
  const element = viewport.value
  const previous = zoom.value
  if (!element) {
    zoom.value = next
    return
  }

  // Where the middle of the viewport sits in unscaled canvas coordinates.
  const centreX = (element.scrollLeft + element.clientWidth / 2) / previous
  const centreY = (element.scrollTop + element.clientHeight / 2) / previous

  zoom.value = next
  // After the wrapper has been re-sized, or the scroller clamps the offset to the old width.
  void nextTick(() => {
    element.scrollLeft = Math.max(0, centreX * next - element.clientWidth / 2)
    element.scrollTop = Math.max(0, centreY * next - element.clientHeight / 2)
    trackScroll()
  })
}

function zoomIn() {
  applyZoom(ZOOM_STEPS.find((step) => step > zoom.value + 0.001) ?? MAX_ZOOM)
}

function zoomOut() {
  applyZoom([...ZOOM_STEPS].reverse().find((step) => step < zoom.value - 0.001) ?? MIN_ZOOM)
}

function resetZoom() {
  applyZoom(1)
}

/**
 * Fit the canvas to the viewport's width — the one zoom that is not a step, because "all of it on
 * screen" is a measurement rather than a preference. Never zooms *in* to fill: a small model blown
 * up to 200% looks like a mistake rather than like a fit.
 */
function fitToWidth() {
  const available = viewport.value?.clientWidth ?? 0
  const width = canvas.value.width
  if (available <= 0 || width <= 0) return
  applyZoom(Math.max(MIN_ZOOM, Math.min(1, available / width)))
}

let panFrom = { x: 0, y: 0, left: 0, top: 0 }

function startPan(event: MouseEvent) {
  // Left button only, and never a drag that begins on something clickable — a slice header and a
  // card are the two things on this canvas a reader actually presses.
  if (event.button !== 0) return
  if ((event.target as HTMLElement | null)?.closest('button')) return
  const element = viewport.value
  if (!element) return

  panning.value = true
  panFrom = { x: event.clientX, y: event.clientY, left: element.scrollLeft, top: element.scrollTop }
  window.addEventListener('mousemove', onPan)
  window.addEventListener('mouseup', endPan)
}

function onPan(event: MouseEvent) {
  const element = viewport.value
  if (!element || !panning.value) return
  element.scrollLeft = panFrom.left - (event.clientX - panFrom.x)
  element.scrollTop = panFrom.top - (event.clientY - panFrom.y)
  trackScroll()
}

function endPan() {
  panning.value = false
  window.removeEventListener('mousemove', onPan)
  window.removeEventListener('mouseup', endPan)
}

// A drag that outlived the component would keep scrolling a detached element for ever.
onBeforeUnmount(endPan)

/**
 * Ctrl/⌘ + wheel is the pinch gesture a trackpad sends; a plain wheel stays scrolling.
 *
 * Continuous and anchored at the CURSOR rather than stepped and anchored at the middle (#296).
 * A pinch is an analogue gesture and snapping it to nine stops feels broken, and the point a
 * reader means by "closer" during a pinch is the one under their fingers — the middle of the
 * viewport is where the old stepped zoom put them instead, which on a 41,000px canvas is a
 * different slice. The stops stay as the button ladder, which is what they were good at.
 */
function onWheel(event: WheelEvent) {
  if (!event.ctrlKey && !event.metaKey) return
  event.preventDefault()

  const element = viewport.value
  const previous = zoom.value
  // Exponential in the delta, so a fast scroll and a slow one covering the same distance land in
  // the same place, and the step is proportional at every scale.
  const next = Math.min(MAX_ZOOM, Math.max(MIN_ZOOM, previous * Math.exp(-event.deltaY / 400)))
  if (!element || next === previous) {
    zoom.value = next
    return
  }

  const bounds = element.getBoundingClientRect()
  // Where the cursor is, in unscaled canvas coordinates.
  const anchorX = (element.scrollLeft + event.clientX - bounds.left) / previous
  const anchorY = (element.scrollTop + event.clientY - bounds.top) / previous

  zoom.value = next
  void nextTick(() => {
    element.scrollLeft = Math.max(0, anchorX * next - (event.clientX - bounds.left))
    element.scrollTop = Math.max(0, anchorY * next - (event.clientY - bounds.top))
    trackScroll()
  })
}

// ------------------------------------------------------------- focus, LOD, minimap, place (#296)
//
// Zoom answers "bigger"; none of this does. #182 gave nine stops and #194 gave a filter bar, and a
// 106-slice model is still ~10,000px wide at the 25% floor. What was missing was navigation: look
// at a region, see less when far out, know where you are, and be able to send someone the view.
//
// All four ride the transform wrapper #182 already built, and none of them reaches into
// `layoutEventModel` — the decisions live in `focus.ts` as pure functions over the laid-out graph,
// so the two viewers' agreement survives.

/** What the reader picked. Separate from focus: a click must not be able to move the viewport. */
const selection = ref<Selection | null>(null)

/** What the reader is looking at, if anything. */
const focus = ref<FocusTarget | null>(null)

/**
 * Where the reader was before they focused, so the way out is the way back.
 *
 * Captured once on entering a focus rather than on every step within one: a reader who walks
 * model → domain → slice and presses Esc means "put me back where I started", not "undo one rung".
 */
const beforeFocus = ref<{ zoom: number; x: number; y: number } | null>(null)

const focusedSlices = computed(() => focusedSliceNames(props.descriptor, focus.value))
// The focused slice's crumb says what its header says, the host's label included
const crumbs = computed(() =>
  breadcrumbFor(props.descriptor, focus.value).map((crumb) => {
    if (crumb.target?.kind !== 'slice') return crumb
    const slice = (props.descriptor?.slices ?? []).find((s) => s.name === crumb.target!.name)
    return slice ? { ...crumb, label: labelOf(slice) } : crumb
  })
)

/** The model's labels by short name, for the lines of a specification body ([EventModelLabel]). */
const modelLabels = computed(() => labelsOf(props.descriptor))

/** The attribute the stylesheet switches on — no re-layout, identical in both consoles. */
const lod = computed(() => lodFor(zoom.value))

/** The scroller's live box, mirrored into reactive state for the minimap's window. */
const scrollState = ref({ x: 0, y: 0, width: 0, height: 0 })

function trackScroll() {
  const element = viewport.value
  if (!element) return
  scrollState.value = {
    x: element.scrollLeft,
    y: element.scrollTop,
    width: element.clientWidth,
    height: element.clientHeight
  }
  reportViewport()
}

function reportViewport() {
  emit('viewport-change', {
    zoom: zoom.value,
    x: scrollState.value.x,
    y: scrollState.value.y,
    focus: focus.value,
    selection: selectionToKey(selection.value),
    technicalDetail: technical.value
  })
}

/**
 * A selected card the behaviour view does not draw hands the selection to its slice: the slice's panels
 * still say what the reader was looking at, and Focus still has something to frame.
 */
function keepSelectionDrawn() {
  const picked = selection.value
  if (picked?.kind !== 'element') return
  const slice = (props.descriptor?.slices ?? []).find((s) => s.name === picked.sliceName)
  const element = (slice?.elements ?? []).find((e) => e.id === picked.id)
  if (element && hiddenKinds.value.has(element.kind)) selection.value = { kind: 'slice', name: picked.sliceName }
}

function setTechnical(on: boolean) {
  if (technical.value === on) return
  technical.value = on
  keepSelectionDrawn()
  reportViewport()
}

function toggleTechnical() {
  setTechnical(!technical.value)
}

watch(
  () => props.technicalDetail,
  (on) => setTechnical(on)
)

function applyViewport(next: { zoom: number; x: number; y: number }) {
  const element = viewport.value
  zoom.value = next.zoom
  if (!element) return
  void nextTick(() => {
    element.scrollLeft = next.x
    element.scrollTop = next.y
    trackScroll()
  })
}

/**
 * Fit a focus target's neighbourhood into the viewport and dim everything else.
 *
 * `scale = clamp(min(vw/w, vh/h))`, then scroll to centre — the arithmetic is in `fitToRect` so it
 * is testable without a DOM. A target that resolves to nothing on the canvas (a slice the filter
 * bar hid) still becomes the focus but leaves the viewport alone: moving someone to an empty
 * rectangle is worse than not moving them.
 */
function focusOn(target: FocusTarget) {
  const element = viewport.value
  if (!beforeFocus.value && element) {
    beforeFocus.value = { zoom: zoom.value, x: element.scrollLeft, y: element.scrollTop }
  }
  focus.value = target

  const rect = rectForSlices(graph.value, focusedSliceNames(props.descriptor, target))
  if (!rect || !element || element.clientWidth <= 0) {
    reportViewport()
    return
  }

  // The scroller only constrains vertically when it actually scrolls vertically. Left unasked,
  // `vh/h` is the zoom the reader already had and the fit does nothing — see `fitToRect`.
  const verticallyBound = element.scrollHeight > element.clientHeight + 1

  applyViewport(
    fitToRect(
      rect,
      { width: element.clientWidth, height: verticallyBound ? element.clientHeight : 0 },
      { min: MIN_ZOOM, max: MAX_ZOOM }
    )
  )
}

/** Focus what is selected. A card focuses the slice that owns it — a card is not a neighbourhood. */
function focusSelection() {
  const name = sliceOfSelection(selection.value)
  if (name) focusOn({ kind: 'slice', name })
}

function clearFocus() {
  const previous = beforeFocus.value
  focus.value = null
  beforeFocus.value = null
  if (previous) applyViewport(previous)
  else reportViewport()
}

/** A crumb is a step out: the model clears the focus, a domain focuses its band. */
function goToCrumb(target: FocusTarget | null) {
  if (target) focusOn(target)
  else clearFocus()
}

function selectElement(node: { id: string; element: EventModelElement; sliceName: string }) {
  selection.value = { kind: 'element', id: node.id, sliceName: node.sliceName }
  reportViewport()
  emit('element-click', node.element)
}

function selectSlice(slice: EventModelSliceDescriptor) {
  selection.value = { kind: 'slice', name: slice.name }
  reportViewport()
  emit('slice-click', slice)
}

/** Dim everything outside the focus. Empty when nothing is focused — never dim the whole model. */
function dimmed(sliceName: string): boolean {
  return focusedSlices.value.size > 0 && !focusedSlices.value.has(sliceName)
}

/**
 * Esc steps out — an open example first, then the focus, then the selection.
 *
 * On `window` rather than on the viewport: the canvas is a scroller nobody clicks into, so keying
 * it would mean Esc worked only after a click that was already ambiguous. Ignored while a text
 * field has the keyboard, so Esc in the filter search clears the search rather than the focus.
 */
function onKeydown(event: KeyboardEvent) {
  if (event.key !== 'Escape') return
  const active = (event.target as HTMLElement | null)?.tagName
  if (active === 'INPUT' || active === 'TEXTAREA') return
  if (openExample.value) {
    event.preventDefault()
    closeExample()
  } else if (focus.value) {
    event.preventDefault()
    clearFocus()
  } else if (selection.value) {
    selection.value = null
    reportViewport()
  }
}

const minimapZoom = computed(() => minimapScale(graph.value))

/**
 * A map of a canvas that fits on two screens answers a question nobody asked, and draws a 30px
 * smudge doing it. Measured on the graph rather than on the viewport, so it does not appear and
 * vanish as someone resizes their window.
 */
const showMinimap = computed(() => props.minimap && worthMapping(graph.value))

function onMinimapGoto(point: { x: number; y: number }) {
  const element = viewport.value
  if (!element) return
  const next = scrollForMinimapPoint(
    point,
    { width: element.clientWidth, height: element.clientHeight },
    zoom.value,
    minimapZoom.value
  )
  element.scrollLeft = next.x
  element.scrollTop = next.y
  trackScroll()
}

/**
 * Land on the host's viewport once the canvas exists.
 *
 * A focus is applied by *re-fitting* rather than by restoring the stored offsets, so a link opened
 * on a narrower window still frames the neighbourhood instead of landing on coordinates measured
 * somewhere else. A plain zoom/scroll link restores exactly, because there nothing was fitted.
 */
function restore(state: Partial<ViewportState> | null | undefined) {
  if (!state) return
  selection.value = selectionFromKey(props.descriptor, state.selection)
  keepSelectionDrawn()

  if (state.focus) {
    focusOn(state.focus)
    return
  }
  if (state.zoom === undefined && state.x === undefined && state.y === undefined) return
  applyViewport({
    zoom: Math.min(MAX_ZOOM, Math.max(MIN_ZOOM, state.zoom ?? zoom.value)),
    x: state.x ?? 0,
    y: state.y ?? 0
  })
}

onMounted(() => {
  globalThis.window.addEventListener('keydown', onKeydown)
  trackScroll()
  restore(props.initialViewport)
})

onBeforeUnmount(() => globalThis.window.removeEventListener('keydown', onKeydown))

// A descriptor swap is a different model: a focus on a slice it does not contain would dim the
// whole canvas with no way to see why.
watch(
  () => props.descriptor,
  () => {
    focus.value = null
    beforeFocus.value = null
    selection.value = null
  }
)

// jasperfx#1378 — a card's colours are three private custom properties, `--_em-card-fill`, `--_em-card-ink`
// and `--_em-card-edge`, which `.em-card` paints. A card is a tint of its kind's colour: the card hands the
// stylesheet its kind's `--em-kind-*` as `--_em-card-kind`, and an outlined kind a tint of none, so it keeps the
// plain card ground, and the stylesheet mixes the three from it. A host, or the dark palette, recolours a kind
// and its tint follows, without this function knowing about themes. The border keeps only its width and style
// inline: an inline `border` shorthand would reset the colour the stylesheet gives it.
function styleFor(element: EventModelElement) {
  const outlined = OUTLINED_KINDS.includes(element.kind)
  const dashed = DASHED_KINDS.includes(element.kind)
  return {
    '--_em-card-kind': kindColorVar(element.kind),
    ...(outlined ? { '--_em-card-tint': '0%' } : {}),
    borderWidth: outlined || dashed ? '2px' : '1.25px',
    borderStyle: dashed ? 'dashed' : 'solid'
  }
}

/**
 * jasperfx#704 — the hotspot behind a Hotspot card, looked up by label.
 *
 * The producer projects each hotspot into an element with `ForLabel(name, Hotspot, hotspot.Text)`,
 * so the label IS the hotspot text and that is the only join available. Worth it: without it a
 * source disagreement renders as a generic magenta sticky indistinguishable from a pending spec,
 * and "the code says this slice emits X; production says X and Y" is the most valuable thing a
 * four-source model produces.
 */
function hotspotFor(node: { element: EventModelElement; sliceName: string }): HotspotDescriptor | null {
  if (node.element.kind !== 'Hotspot') return null
  const slice = graph.value.slices.find((s) => s.name === node.sliceName)
  // jasperfx#1003 — a pattern violation rides on `patternViolations`, not `hotspots`, but its card
  // joins the same way.
  return (slice ? hotspotsOf(slice.descriptor) : []).find((h) => h.text === node.element.label) ?? null
}

// ------------------------------------------------------------ jasperfx#1438: delivery and ordering

/**
 * The delivery and ordering badges a message card shows (`delivery.ts`). Null for a card that is not a
 * message, and for a message that stays in the process, which shows nothing.
 */
function cardBadges(node: { element: EventModelElement }): MessageBadges | null {
  return props.descriptor ? badgesFor(props.descriptor, node.element) : null
}

/** The legend is drawn when a card on the canvas carries a badge, so a model without them is unchanged. */
const showDeliveryLegend = computed(() => graph.value.nodes.some((node) => cardBadges(node) !== null))

/** The legend's glyphs, in the order the guarantees strengthen. */
const DELIVERY_LEGEND = (['FireAndForget', 'AtMostOnce', 'AtLeastOnce', 'EffectivelyOnce'] as const).map((g) => ({
  guarantee: g,
  glyph: DELIVERY_GLYPH[g],
  text: DELIVERY_TEXT[g]
}))

/**
 * Tooltip text. The type's full name stays the headline where there is one; the ladder rung and a
 * disagreement's two claims are appended, because both are exactly the kind of thing you want on
 * hover rather than crowding the card. A labelled card ([EventModelLabel]) leads with its label, which
 * the card may have clamped, and gives the full name under it.
 */
function titleFor(node: { id: string; element: EventModelElement; sliceName: string }): string {
  const type = node.element.type
  const parts: string[] = isLabelled(type)
    ? [node.element.label, type!.fullName ?? type!.name]
    : [type?.fullName ?? node.element.label]

  const provenance = node.element.provenance
  if (provenance) parts.push(PROVENANCE_LABEL[provenance] ?? provenance)

  const hotspot = hotspotFor(node)
  if (
    (hotspot?.origin === 'SourceDisagreement' || hotspot?.origin === 'SliceCollision') &&
    hotspot.winningClaim &&
    hotspot.losingClaim
  ) {
    parts.push(
      `Kept: ${hotspot.winningClaim.provenance} claims ${hotspot.winningClaim.value}`,
      `Dropped: ${hotspot.losingClaim.provenance} claims ${hotspot.losingClaim.value}`
    )
  }

  // jasperfx#1084 — the disagreements this card's badge stands for.
  const disagreements = cardDisagreements(node)
  if (disagreements.length > 0) parts.push('Sources disagree', ...disagreementLines(disagreements))

  // jasperfx#1438 — the delivery and ordering badges, in words: the glyphs are never the only signal.
  const badges = cardBadges(node)
  if (badges?.delivery) parts.push(badges.delivery.label)
  if (badges?.ordering) parts.push(badges.ordering.label)

  // jasperfx#1298 — the description, on hover rather than on the card: a card is a name.
  if (node.element.description) parts.push(node.element.description)

  // jasperfx#1297 — the tags an event carries, spelled out beside the chips.
  const tags = cardTags(node)
  if (tags.length > 0) parts.push(`Tags: ${tags.join(', ')}`)

  return parts.join('\n')
}

// ------------------------------------------------------------ jasperfx#1297: consistency boundaries

// Tags and boundaries say how the code stays consistent, not what the domain says, so they are drawn
// only in the implementation view.

/** The tags an event card carries, from its slice's `eventTags`. Empty for every other kind, and in the behaviour view. */
function cardTags(node: { element: EventModelElement; sliceName: string }): string[] {
  if (!technical.value) return []
  const slice = sliceOf(node)
  return slice ? tagsOf(slice, node.element) : []
}

/** A column sits inside a Dynamic Consistency Boundary when its slice reads anything by tag. Unmarked in the behaviour view. */
function isDcb(slice: EventModelSliceDescriptor): boolean {
  return technical.value && isDcbSlice(slice)
}

/**
 * The slice the selection is in, as a descriptor — what the two detail panels below the canvas are
 * about. A card selects its slice's panel too, since a boundary is a statement about the slice.
 */
const selectedSlice = computed<EventModelSliceDescriptor | null>(() => {
  const name = sliceOfSelection(selection.value)
  if (!name) return null
  return graph.value.slices.find((s) => s.name === name)?.descriptor ?? null
})

/**
 * The consistency boundary of the selected slice, resolved against the whole model: each read (model or
 * projection, by which tag, from which command member), the event types it folds, and the resulting query
 * in the dcb.events shape. Null when the selection is not a DCB slice, and in the behaviour view.
 */
const boundary = computed(() => {
  const slice = selectedSlice.value
  return slice && technical.value ? consistencyBoundaryFor(props.descriptor, slice) : null
})

function termText(term: { tag: string; member: string | null; eventTypes: { name: string }[] }): string {
  return queryTermText(term)
}

// ------------------------------------------------------------------- jasperfx#1298: structure

/** The cadence of a scheduled automation, for the column header. */
function scheduleFor(slice: EventModelSliceDescriptor): string | null {
  return scheduleLabel(slice.schedule)
}

/** The actor on the slice's trigger, for the trigger card's badge. */
function actorFor(node: { element: EventModelElement; sliceName: string }): string | null {
  if (node.element.kind !== 'Trigger') return null
  return sliceOf(node)?.actor?.name ?? null
}

function actorTitle(slice: EventModelSliceDescriptor): string | null {
  const actor = slice.actor
  if (!actor) return null
  const roles = actor.requiredRoles ?? []
  return roles.length > 0 ? `${actor.name} — requires ${roles.join(', ')}` : actor.name
}

/**
 * The slice header's tooltip: what the header says, then the slice's name when that is the producer's label
 * ([EventModelLabel]), then its description when it has one. A host's own label is the host's business, so
 * it gets no second line.
 */
function sliceTitle(slice: EventModelSliceDescriptor): string {
  const shown = labelOf(slice)
  const parts = [shown]
  if (shown !== slice.name && shown === slice.label) parts.push(slice.name)
  if (slice.description) parts.push(slice.description)
  return parts.join('\n')
}

/**
 * A stream row's tooltip: its caption, and the aggregate's full name under it when the caption is a label
 * ([EventModelLabel]) rather than the full name's last part.
 */
function streamRowTitle(row: { key: string | null; label: string | null }): string {
  if (row.key === null || row.label === null) {
    return row.label ?? 'On no aggregate stream — published messages, and events of a slice that writes no aggregate'
  }
  const shortName = row.key.split(/[.+]/).pop()
  return row.label === shortName || row.label === row.key ? row.label : `${row.label}\n${row.key}`
}

// ------------------------------------------------------------------- jasperfx#1299: field trails

/** The field the reader picked in the fields panel, by name, on the selected card's type. */
const selectedField = ref<string | null>(null)

/** The selected card, when the selection is a card. */
const selectedNode = computed(() => {
  const picked = selection.value
  if (picked?.kind !== 'element') return null
  return graph.value.nodes.find((n) => n.id === picked.id) ?? null
})

/** The shape of the selected card's type, when the model carries one — what the fields panel lists. */
const selectedShape = computed(() => {
  const node = selectedNode.value
  return node ? shapeOf(props.descriptor, node.element.type) : null
})

/** The fields of the selected card's type nothing supplies, by name (jasperfx#1299). */
const selectedUnmatched = computed(() => {
  const node = selectedNode.value
  if (!node?.element.type) return new Set<string>()
  return unmatchedFields(props.descriptor, node.sliceName, node.element.type)
})

/** The trail the selected field leaves across the selected card's slice. */
const trail = computed(() => {
  const node = selectedNode.value
  const slice = selectedSlice.value
  if (!node || !slice || !selectedField.value) return null
  return fieldTrail(props.descriptor, slice, node.element, selectedField.value)
})

function pickField(name: string) {
  selectedField.value = selectedField.value === name ? null : name
}

/** Where a card stands on the current trail: on it, off it, or no trail at all. */
function trailState(nodeId: string): 'on' | 'off' | undefined {
  const current = trail.value
  if (!current) return undefined
  return current.elementIds.has(nodeId) ? 'on' : 'off'
}

/** How many questions the model asks about a slice's fields, for the header badge. */
function questionCount(sliceName: string): number {
  return questionsFor(props.descriptor, sliceName).length
}

function questionsTitle(sliceName: string): string {
  return questionsFor(props.descriptor, sliceName)
    .map((q) => q.text)
    .join('\n')
}

// A new selection is a new card: a field picked on the last one means nothing on this one.
watch(selection, () => {
  selectedField.value = null
})

/**
 * bobcat#181 — an edge as an SVG polyline. The points are `layout.ts`'s routing decision, not this
 * component's: two viewers drawing the same descriptor differently is what this package exists to
 * prevent, and a route is as much a rendering claim as a coordinate.
 */
function pointsFor(edge: { points: ReadonlyArray<{ x: number; y: number }> }): string {
  return edge.points.map((p) => `${p.x},${p.y}`).join(' ')
}

/**
 * bobcat#180 — the label, split at the points a reader would break it themselves.
 *
 * Rendered with a `<wbr>` between segments because CSS offers a browser break opportunities at
 * spaces and hyphens and nowhere else: `DepositMoneyIntoAccount` and `POST /accounts/{id}/deposit`
 * are each one unbreakable word to the layout engine, which is exactly why the old fixed-width
 * card clipped them.
 */
function segmentsFor(element: EventModelElement): string[] {
  return segmentLabel(element.label ?? '')
}

/**
 * bobcat#178 — a source disagreement is a FINDING, and the card has to say so.
 *
 * The producer makes the hotspot's text the element label, so the card used to lead with the role
 * name and a clipped sentence: *"EmittedEvents: Derived claims ClaimResult; Declared claims
 * NodeClaimed, Cl…"*. The reviewer who designed the feature read it as a malformed events list,
 * which is the whole finding — nothing on the card said two sources disagreed, and the one thing
 * a four-source model produces that nothing else can deserves better than tooltip-only.
 *
 * So a hotspot card renders structure instead of prose: what kind of finding it is, then (for a
 * disagreement) the role and the two claims with their rungs, kept first. The claims are typed on
 * the descriptor — `role`, `winningClaim`, `losingClaim` — so none of this is parsed back out of
 * the sentence.
 */
const HOTSPOT_ORIGIN_LABEL: Record<string, string> = {
  SourceDisagreement: 'Sources disagree',
  SliceCollision: 'Slice name collision',
  ModelCollapse: 'Models collapsed',
  PendingSpecification: 'Pending spec',
  Prose: 'Note',
  PatternViolation: 'Pattern violation',
  // jasperfx#1308 — a hint marked as a guess with Inferred()
  InferredHint: 'Inferred'
}

function originLabelFor(hotspot: HotspotDescriptor): string {
  // jasperfx#1307 — an Example Mapping question is a prose hotspot that says so
  if (hotspot.isQuestion) return 'Question'
  return HOTSPOT_ORIGIN_LABEL[hotspot.origin] ?? hotspot.origin
}

/** The two claims of a disagreement, kept first — null unless both are on the descriptor. */
function claimsFor(hotspot: HotspotDescriptor) {
  // A slice collision (jasperfx#954) carries its two handlers the same way a disagreement carries its claims
  if (hotspot.origin !== 'SourceDisagreement' && hotspot.origin !== 'SliceCollision') return null
  const kept = hotspot.winningClaim
  const dropped = hotspot.losingClaim
  // A disagreement whose pair did not survive the wire degrades to its text, never to half a
  // finding with one side missing.
  return kept && dropped ? { kept, dropped } : null
}

/** A trigger card whose label is an HTTP route renders its verb as a badge (#184). */
function routeFor(element: EventModelElement) {
  return element.kind === 'Trigger' ? parseRoute(element.label ?? '') : null
}

/**
 * A slice *named* for its route gets the same treatment (#184 follow-on).
 *
 * Wolverine names a query slice for its verb and route — `GET /api/clients/{id}/accounts` — so the
 * header spends its scarcest width on a word the glyph beside it has already said. Badging the verb
 * costs the header three characters instead of eight and makes the path start where the eye
 * expects it. The name itself is untouched; this is only how it is drawn.
 */
function sliceRouteFor(slice: EventModelSliceDescriptor) {
  return parseRoute(labelOf(slice))
}

/** What the header says: the host's label, else the producer's ([EventModelLabel]), else the name. */
function labelOf(slice: EventModelSliceDescriptor): string {
  return props.sliceLabel?.(slice) || sliceLabelOf(slice)
}

/**
 * The slice name's font size at each level of detail, as the stylesheet sets it (`.em-slice-name`,
 * and its counter-scaled `overview` rule). Here so the room for a name is estimated at the size it is
 * drawn at.
 */
const SLICE_NAME_FONT_SIZE = { detail: 15, compact: 15, overview: 40 } as const

/**
 * What the header's other controls take from a column at `detail` and `compact`: the collapse and
 * focus buttons, the specification badge and the gaps between them. At `overview` they are hidden and
 * the name has the column to itself.
 */
const SLICE_HEADER_CHROME_WIDTH = 96

/**
 * jasperfx#1334 — a column too narrow for even a few letters of its name draws none, rather than two
 * letters and a dot running into the next column; the name stays on the hover and the aria-label. A
 * name that has room is cut to its column by the stylesheet, with the full name on the hover too.
 */
function nameElided(slice: LaidOutSlice): boolean {
  const level = lod.value
  const available = slice.width - 8 - (level === 'overview' ? 0 : SLICE_HEADER_CHROME_WIDTH)
  return !hasRoomForName(labelOf(slice.descriptor), available, SLICE_NAME_FONT_SIZE[level])
}

/** The slice a card belongs to, for the badge slot. */
function sliceOf(node: { sliceName: string }): EventModelSliceDescriptor | undefined {
  return graph.value.slices.find((s) => s.name === node.sliceName)?.descriptor
}

/**
 * bobcat#184 — the slice's trigger kind, as a glyph and a tooltip.
 *
 * `triggerKind` is on every derived slice and was rendered nowhere. The tooltip carries
 * `triggerOrigin` with it, which is where the route lives now that wolverine#4181 has stopped the
 * HTTP source claiming `TriggerLabel` — so the human label stays on the card and the machine
 * detail is one hover away instead of eating a column of width.
 */
function triggerIconFor(slice: EventModelSliceDescriptor): string | null {
  const kind = slice.triggerKind
  return kind ? (TRIGGER_ICON[kind] ?? null) : null
}

function triggerTitleFor(slice: EventModelSliceDescriptor): string {
  const kind = slice.triggerKind
  const parts = [kind ? (TRIGGER_KIND_LABEL[kind] ?? kind) : 'Trigger']
  const origin = triggerOriginTextFor(slice.triggerOrigin)
  if (origin) parts.push(origin)
  // Who, beside how: a declared Human the merge kept next to the derived kind.
  if (slice.triggeredBy && slice.triggeredBy !== kind) {
    parts.push(`by ${TRIGGER_KIND_LABEL[slice.triggeredBy] ?? slice.triggeredBy}`)
  }
  return parts.join(' · ')
}

/**
 * The trigger origin as display text. It is an object on the wire; the label is pre-rendered by the
 * producer, so prefer it and fall back to the structured fields.
 */
function triggerOriginTextFor(origin: EventModelSliceDescriptor['triggerOrigin']): string | null {
  if (!origin) return null
  if (typeof origin === 'string') return origin
  if (origin.label) return origin.label
  if (origin.httpRoute) return [origin.httpMethod, origin.httpRoute].filter(Boolean).join(' ')
  if (origin.grpcService) return [origin.grpcService, origin.grpcMethod].filter(Boolean).join('/')
  return null
}

/**
 * bobcat#183 — how many specifications are bound to this slice, as the header's badge.
 *
 * The count is the point, not decoration: a slice with no spec is the drift case the canvas
 * already colours orange, and until now the only way to learn a slice HAD specs was to click it.
 * Where the host supplied run evidence the badge carries the verdict too (`outcomeFor`), so a
 * failing slice says so at the same glance.
 */
function specCountFor(slice: EventModelSliceDescriptor): number {
  return (slice.specifications ?? []).length
}

function specLabelFor(slice: EventModelSliceDescriptor): string {
  const count = specCountFor(slice)
  if (count === 0) return 'no spec'
  return count === 1 ? '1 spec' : `${count} specs`
}

/** The bound identities, on hover — the drill-down is a click away, the list should not be. */
function specTitleFor(slice: EventModelSliceDescriptor): string {
  const specs = slice.specifications ?? []
  if (specs.length === 0) return 'No specification is bound to this slice'
  return specs.map((spec) => spec.identity).join('\n')
}

// ------------------------------------------------------------------- jasperfx#1300: examples

/**
 * The bound specifications of a slice that carry a body, each lowered to its given / when / then lines
 * for the strip under the column. A declared slice imported from a board has these before any spec file
 * exists, which is the whole point: the canvas can show what a slice is FOR, not only that it has specs.
 * The verdict badge above is untouched — a body says what the example states, never how it ran.
 */
function examplesFor(slice: EventModelSliceDescriptor) {
  return examplesOf(slice).map(exampleOf)
}

/**
 * One bound specification as the strip draws it. A specification with no body is its name and nothing under it.
 * The lines name types and fields by the model's labels ([EventModelLabel]) where it has them.
 */
function exampleOf(specification: SpecificationDescriptor) {
  return {
    specification,
    name: scenarioOf(specification),
    status: specification.body?.status ?? 'Normal',
    steps: stepsOf(specification.body, modelLabels.value),
    title: exampleText(specification, modelLabels.value)
  }
}

// ------------------------------------------------------------------- the example panel

/**
 * The example the reader opened from its pill, by its slice and its identity. A pill shows a name and how it
 * ran; its given / when / then are on its tooltip and, opened, in a panel below the canvas, where a line is not
 * cut at the column's edge. Opening one is the reader's own business: it does not select the slice or tell the
 * host, whose answer to a selected slice may be a drawer over the canvas.
 */
const openExampleKey = ref<{ slice: string; identity: string } | null>(null)

function isOpenExample(sliceName: string, identity: string): boolean {
  const open = openExampleKey.value
  return open?.slice === sliceName && open.identity === identity
}

/** A second click of the open pill closes it; a click of another pill opens that one instead. */
function toggleExample(sliceName: string, identity: string) {
  openExampleKey.value = isOpenExample(sliceName, identity) ? null : { slice: sliceName, identity }
}

function closeExample() {
  openExampleKey.value = null
}

const VERDICT_TEXT: Record<string, string> = { passed: 'passed', failed: 'failed', notRun: 'not run' }

/** The open example, or nothing when its slice is not drawn any more (filtered out, collapsed, gone). */
const openExample = computed(() => {
  const key = openExampleKey.value
  if (!key) return null
  const slice = graph.value.slices.find((s) => s.name === key.slice && !s.collapsed)
  const specification = (slice?.descriptor.specifications ?? []).find((s) => s.identity === key.identity)
  if (!slice || !specification) return null

  const example = exampleOf(specification)
  // The steps under their keyword, a keyword once per run of steps: given … / when … / then …
  const groups: { keyword: SpecificationStep['keyword']; steps: SpecificationStep[] }[] = []
  for (const step of example.steps) {
    const last = groups[groups.length - 1]
    if (last?.keyword === step.keyword) last.steps.push(step)
    else groups.push({ keyword: step.keyword, steps: [step] })
  }
  const outcome = props.sliceOutcomes?.[specification.identity] ?? null
  return {
    ...example,
    slice: slice.descriptor,
    rule: claimedRuleOf(specification),
    note: specification.body?.note ?? null,
    outcome,
    verdict: outcome ? VERDICT_TEXT[outcome] : null,
    groups
  }
})

// ------------------------------------------------------------------- jasperfx#1307: rules and questions

/**
 * The slice's rules, each with the specifications claiming it, for the strip under the column. The
 * grouping is the descriptor's (`exampleMap`), and so is what is missing (`ruleHotspots`): a rule nobody
 * has an example for, a claim on a rule the slice does not declare. The verdict is the host's run
 * evidence, joined by identity, and absent when the host gave none.
 */
function rulesFor(slice: EventModelSliceDescriptor) {
  return ruleGroupsOf(slice).map((group) => ({
    key: group.rule?.text ?? '',
    text: group.rule?.text ?? null,
    declared: group.rule ? group.rule.declared !== false : null,
    finding: group.hotspot?.origin ?? null,
    verdict: group.rule ? ruleVerdictOf(group.rule, props.sliceOutcomes) : null,
    title: group.hotspot?.text ?? group.rule?.text ?? 'Specifications that claim no rule',
    examples: group.specifications.map(exampleOf)
  }))
}

/** How many rules the strip lists for a slice: the declared ones and the ones only a specification claims. */
function ruleCountFor(slice: EventModelSliceDescriptor): number {
  return slice.exampleMap?.rules?.length ?? 0
}

function openQuestionCount(slice: EventModelSliceDescriptor): number {
  return openQuestionsOf(slice).length
}

function openQuestionsTitle(slice: EventModelSliceDescriptor): string {
  return openQuestionsOf(slice)
    .map((q) => q.text)
    .join('\n')
}

function splitTitle(slice: EventModelSliceDescriptor): string {
  return `${ruleCountFor(slice)} rules on one slice: a candidate for splitting`
}

/** The slice's outcome, if run evidence named any of its specifications. */
function outcomeFor(sliceName: string): string | null {
  const outcomes = props.sliceOutcomes
  if (!outcomes) return null
  const slice = graph.value.slices.find((s) => s.name === sliceName)
  const identities = (slice?.descriptor.specifications ?? []).map((s) => s.identity)
  if (identities.some((id) => outcomes[id] === 'failed')) return 'failed'
  if (identities.some((id) => outcomes[id] === 'notRun')) return 'notRun'
  if (identities.length > 0 && identities.every((id) => outcomes[id] === 'passed')) return 'passed'
  return null
}
</script>

<template>
  <div class="em-canvas" data-testid="event-model" :data-em-theme="theme">
    <p v-if="isEmpty" class="em-empty" data-testid="event-model-empty">
      No slices to render.
    </p>
    <template v-else>
      <!-- bobcat#182 — 36 slices do not fit at 100%, and 121 (CritterWatch's merged fleet model)
           are not close. Stops rather than a continuous ramp, plus a measured fit-to-width. -->
      <div class="em-toolbar">
        <!-- issue #296 — the breadcrumb IS the way out: each crumb is a step up the focus ladder
             (model → domain → slice), and Esc does the whole journey at once. -->
        <nav v-if="crumbs.length > 0" class="em-crumbs" data-testid="event-model-crumbs">
          <template v-for="(crumb, index) in crumbs" :key="`${index}-${crumb.label}`">
            <span v-if="index > 0" class="em-crumb-sep" aria-hidden="true">›</span>
            <button
              type="button"
              class="em-crumb"
              :data-current="index === crumbs.length - 1 ? 'true' : undefined"
              :disabled="index === crumbs.length - 1"
              @click="goToCrumb(crumb.target)"
            >
              {{ crumb.label }}
            </button>
          </template>
          <button
            type="button"
            class="em-zoom em-focus-clear"
            title="Clear the focus (Esc)"
            data-testid="focus-clear"
            @click="clearFocus"
          >
            ✕
          </button>
        </nav>

        <!-- Select a slice or a card, then focus its neighbourhood. Two controls rather than one
             because a click that moved the viewport would be a click that lost your place. -->
        <button
          type="button"
          class="em-zoom em-focus"
          data-testid="focus-selection"
          :disabled="selection === null"
          :title="
            selection === null
              ? 'Select a slice or a card first'
              : `Focus ${sliceOfSelection(selection)} and its neighbours`
          "
          @click="focusSelection"
        >
          Focus
        </button>
        <!-- #295 — links: all / selected / none. Three states because the honest answer depends on
             what the reader is doing, and "none" is the canvas as it was before links existed,
             which is still a legitimate way to read the slices themselves. -->
        <button
          type="button"
          class="em-zoom em-links-mode"
          :data-mode="linkMode"
          :title="`Links: ${linkMode} — click to cycle`"
          data-testid="link-mode"
          @click="cycleLinkMode"
        >
          ⇢ {{ linkMode }}
        </button>
        <!-- The implementation: the handlers, aggregates, messages and projections, with the consistency
             tags and boundaries. Hidden, the canvas is the behaviour view, the Event Modeling board a domain
             expert reads. The label names what a click does, so the button carries no pressed state. Beside
             the link control because both change how the canvas reads, where the filter bar picks slices. -->
        <button
          type="button"
          class="em-zoom em-implementation"
          data-testid="implementation-toggle"
          :title="
            technical
              ? 'Hide the handlers, aggregates, messages, projections and consistency boundaries: show only what happens'
              : 'Show how the code does it: handlers, aggregates, messages, projections, consistency boundaries'
          "
          @click="toggleTechnical"
        >
          {{ technical ? 'Hide implementation' : 'Show implementation' }}
        </button>
        <button
          type="button"
          class="em-zoom em-zoom-out"
          title="Zoom out"
          :disabled="zoom <= MIN_ZOOM"
          @click="zoomOut"
        >
          −
        </button>
        <button type="button" class="em-zoom em-zoom-level" title="Reset to 100%" @click="resetZoom">
          {{ Math.round(zoom * 100) }}%
        </button>
        <button
          type="button"
          class="em-zoom em-zoom-in"
          title="Zoom in"
          :disabled="zoom >= MAX_ZOOM"
          @click="zoomIn"
        >
          +
        </button>
        <button type="button" class="em-zoom em-zoom-fit" title="Fit to width" @click="fitToWidth">
          Fit
        </button>
      </div>

      <!-- jasperfx#1438 — what the delivery and ordering badges mean. Drawn only when a card carries one. -->
      <div
        v-if="showDeliveryLegend"
        class="em-delivery-legend"
        data-testid="delivery-legend"
        role="note"
        aria-label="Delivery and ordering badges"
      >
        <span class="em-delivery-legend-title">Delivery</span>
        <span
          v-for="entry in DELIVERY_LEGEND"
          :key="entry.guarantee"
          class="em-delivery-legend-entry"
          :data-guarantee="entry.guarantee"
        >
          <span class="em-delivery-badge" data-state="declared" aria-hidden="true">{{ entry.glyph }}</span>
          {{ entry.text }}
        </span>
        <span class="em-delivery-legend-entry" data-ordering="Sequential">
          <span class="em-ordering-badge" data-state="declared" aria-hidden="true">{{ SEQUENTIAL_GLYPH }}</span>
          sequential
        </span>
        <span class="em-delivery-legend-entry" data-ordering="OrderedBy">
          <span class="em-ordering-badge" data-state="declared" aria-hidden="true">by Key</span>
          in order per key
        </span>
        <span class="em-delivery-legend-entry" data-state-key="declared">
          <span class="em-delivery-badge" data-state="declared" aria-hidden="true">≥1</span>
          declared
        </span>
        <span class="em-delivery-legend-entry" data-state-key="inferred">
          <span class="em-delivery-badge" data-state="inferred" aria-hidden="true">≥1</span>
          inferred from the configuration
        </span>
        <span class="em-delivery-legend-entry" data-state-key="disagreement">
          <span class="em-delivery-badge" data-state="disagreement" aria-hidden="true">≥1</span>
          declared, but the configuration disagrees
        </span>
      </div>

      <!-- issue #194 — zoom cannot make 106 slices navigable, so narrow the model instead.
           Every control here resolves to `hiddenSliceNames`, a pure function; the layout is
           handed a set of names and never learns a filter exists. -->
      <!-- Each kind of chip is a labelled row of its own: the groups follow different orders (domains
           A to Z, chapters and actors the board's), and unlabelled in one stream they read as one
           shuffled list. The label is the group's accessible name, so it is hidden from a screen
           reader rather than read twice. -->
      <div v-if="filterable" class="em-filterbar" data-testid="event-model-filter">
        <div class="em-filter-top">
          <input
            class="em-filter-search"
            type="search"
            placeholder="Find a slice…"
            data-testid="filter-search"
            :value="filter.search ?? ''"
            @input="updateFilter({ search: ($event.target as HTMLInputElement).value })"
          />
          <!-- Always shown, not only while filtering: a canvas that silently renders a subset is
               how a reader concludes a slice does not exist. -->
          <span class="em-filter-count" data-testid="filter-count">
            {{ shownSlices }} of {{ totalSlices }}
          </span>
          <button
            v-if="filtering"
            type="button"
            class="em-filter-clear"
            data-testid="filter-clear"
            @click="clearFilter"
          >
            clear
          </button>
        </div>

        <template v-if="availableDomains.length > 0">
          <span class="em-filter-label" aria-hidden="true" title="Domains, A to Z">Domain</span>
          <div class="em-filter-domains" role="group" aria-label="Domain">
            <button
              v-for="domain in availableDomains"
              :key="domain"
              type="button"
              class="em-filter-chip"
              :data-domain="domain"
              :data-on="filter.domains?.has(domain) ? 'true' : undefined"
              :aria-pressed="filter.domains?.has(domain) ? 'true' : 'false'"
              @click="toggleDomain(domain)"
            >
              {{ domain }}
            </button>
          </div>
        </template>

        <!-- #298 — chapter chips in the model's own order: a chapter is a span of the timeline, so
             alphabetising them would shuffle the story, and they would no longer match the bands. -->
        <template v-if="availableChapters.length > 0">
          <span class="em-filter-label" aria-hidden="true" title="Chapters, in the order of the board">Chapter</span>
          <div class="em-filter-domains em-filter-chapters" role="group" aria-label="Chapter">
            <button
              v-for="chapter in availableChapters"
              :key="chapter"
              type="button"
              class="em-filter-chip em-filter-chip-chapter"
              :data-chapter="chapter"
              :data-on="filter.chapters?.has(chapter) ? 'true' : undefined"
              :aria-pressed="filter.chapters?.has(chapter) ? 'true' : 'false'"
              @click="toggleChapter(chapter)"
            >
              {{ chapter }}
            </button>
          </div>
        </template>

        <!-- jasperfx#1298 — actor chips: the grouping an actor lane gives a board, as a filter. In
             first-appearance order like chapters, because the actors appear along the timeline. -->
        <template v-if="availableActors.length > 0">
          <span class="em-filter-label" aria-hidden="true" title="Actors, in the order of the board">Actor</span>
          <div
            class="em-filter-domains em-filter-actors"
            role="group"
            aria-label="Actor"
            data-testid="filter-actors"
          >
            <button
              v-for="actor in availableActors"
              :key="actor"
              type="button"
              class="em-filter-chip em-filter-chip-actor"
              :data-actor="actor"
              :data-on="filter.actors?.has(actor) ? 'true' : undefined"
              :aria-pressed="filter.actors?.has(actor) ? 'true' : 'false'"
              @click="toggleActor(actor)"
            >
              {{ actor }}
            </button>
          </div>
        </template>

        <!-- The drift view. `unbound` is the one that earns its place: on the measured model 125
             of 125 slices had no spec, and "which ones do" is the whole question. -->
        <span class="em-filter-label" aria-hidden="true" title="Only the slices that match">Show</span>
        <div class="em-filter-domains em-filter-status" role="group" aria-label="Show">
          <button
            type="button"
            class="em-filter-chip"
            data-testid="filter-unbound"
            :data-on="filter.specs === 'unbound' ? 'true' : undefined"
            :aria-pressed="filter.specs === 'unbound' ? 'true' : 'false'"
            title="Only slices with no bound specification"
            @click="updateFilter({ specs: filter.specs === 'unbound' ? 'any' : 'unbound' })"
          >
            no spec
          </button>
          <button
            type="button"
            class="em-filter-chip"
            data-testid="filter-bound"
            :data-on="filter.specs === 'bound' ? 'true' : undefined"
            :aria-pressed="filter.specs === 'bound' ? 'true' : 'false'"
            title="Only slices with at least one bound specification"
            @click="updateFilter({ specs: filter.specs === 'bound' ? 'any' : 'bound' })"
          >
            has spec
          </button>
          <button
            type="button"
            class="em-filter-chip"
            data-testid="filter-hotspots"
            :data-on="filter.hotspotsOnly ? 'true' : undefined"
            :aria-pressed="filter.hotspotsOnly ? 'true' : 'false'"
            title="Only slices carrying a hotspot"
            @click="updateFilter({ hotspotsOnly: !filter.hotspotsOnly })"
          >
            hotspots
          </button>
        </div>
      </div>

      <!-- Every slice filtered out: said in place of the canvas, below the controls that did it, so the
           reader can change or clear the filter rather than reload. "No slices to render" would say the
           model is empty. -->
      <p v-if="noMatch" class="em-no-match" data-testid="event-model-no-match">
        <span class="em-no-match-text">No slice matches the filter.</span>
        <button type="button" class="em-filter-clear" @click="clearFilter">clear filter</button>
      </p>
      <div
        v-else
        ref="viewport"
        class="em-viewport"
        :data-panning="panning ? 'true' : undefined"
        :data-lod="lod"
        :data-focused="focus ? 'true' : undefined"
        @mousedown="startPan"
        @wheel="onWheel"
        @scroll="trackScroll"
      >
        <div
          class="em-zoomed"
          :style="{
            width: `${scaledSize.width}px`,
            height: `${scaledSize.height}px`,
            transform: `scale(${zoom})`
          }"
        >
          <div class="em-scroll" :style="{ gap: `${GUTTER_GAP}px`, padding: `${CANVAS_PADDING}px` }">
          <div class="em-lane-gutter" :style="{ flexBasis: `${GUTTER_WIDTH}px` }">
            <div
              v-for="lane in graph.lanes"
              :key="lane.lane"
              class="em-lane-label"
              :data-lane="lane.lane"
              :data-split="lane.rows.length > 1 ? 'true' : undefined"
              :data-empty="lane.empty ? 'true' : undefined"
              :style="{ top: `${lane.y}px`, height: `${lane.height}px` }"
            >
              {{ LANE_LABEL[lane.lane] }}
            </div>
            <!-- #299 — one caption per stream row, in the gutter under the lane's own caption.
                 Only ever rendered for a lane the layout actually split, so a model with one
                 aggregate has no second column of text to explain. -->
            <div
              v-for="row in streamRows"
              :key="`row-label-${row.key ?? 'unassigned'}`"
              class="em-stream-row-label"
              :data-unassigned="row.key === null ? 'true' : undefined"
              :data-empty="row.empty ? 'true' : undefined"
              :title="streamRowTitle(row)"
              :style="{ top: `${row.y}px`, height: `${row.height}px` }"
            >
              {{ row.label ?? '—' }}
            </div>
          </div>

          <div class="em-plot" :style="{ width: `${graph.width}px`, height: `${graph.height}px` }">
            <div
              v-for="lane in graph.lanes"
              :key="`band-${lane.lane}`"
              class="em-lane-band"
              :data-lane="lane.lane"
              :data-empty="lane.empty ? 'true' : undefined"
              :style="{ top: `${lane.y}px`, height: `${lane.height}px`, width: `${graph.width}px` }"
            />

            <!-- #299 — the rows' own banding. It alternates rather than drawing a rule per row:
                 the lane band already owns the rules, and a second set of hairlines inside it reads
                 as four lanes rather than as one lane of streams. This is also what still separates
                 the rows at `overview`, where the captions are gone. -->
            <div
              v-for="(row, index) in streamRows"
              :key="`row-band-${row.key ?? 'unassigned'}`"
              class="em-stream-band"
              :data-alt="index % 2 === 1 ? 'true' : undefined"
              :style="{ top: `${row.y}px`, height: `${row.height}px`, width: `${graph.width}px` }"
            />

            <!-- #298 — chapter bands: the wide arrow eventmodelers.ai draws over a chapter's slices,
                 one per contiguous run in declaration order (the canvas never reorders). A band is
                 a button because it is the focus rung above slice: click it and the chapter fits the
                 viewport, the same way a slice's ⌖ does. -->
            <button
              v-for="(band, index) in graph.chapters"
              :key="`chapter-${index}-${band.name}`"
              type="button"
              class="em-chapter-band"
              :data-chapter="band.name"
              :data-focused="focus?.kind === 'chapter' && focus.name === band.name ? 'true' : undefined"
              :data-dimmed="focusedSlices.size > 0 && !band.slices.some((s) => focusedSlices.has(s)) ? 'true' : undefined"
              :title="`Focus the ${band.name} chapter (${band.slices.length} slice${band.slices.length === 1 ? '' : 's'})`"
              :style="{ left: `${band.x}px`, top: `${band.y}px`, width: `${band.width}px`, height: `${band.height}px` }"
              @click.stop="focusOn({ kind: 'chapter', name: band.name })"
            >
              <span class="em-chapter-name">{{ band.name }}</span>
            </button>

            <div
              v-for="slice in graph.slices"
              :key="`slice-${slice.name}`"
              class="em-slice"
              :data-slice="slice.name"
              :data-pattern="slice.descriptor.pattern ?? undefined"
              :data-dcb="isDcb(slice.descriptor) ? 'true' : undefined"
              :data-actor="slice.descriptor.actor?.name ?? undefined"
              :data-outcome="outcomeFor(slice.name) ?? undefined"
              :data-dimmed="dimmed(slice.name) ? 'true' : undefined"
              :data-selected="selection?.kind === 'slice' && selection.name === slice.name ? 'true' : undefined"
              :style="{
                left: `${slice.x}px`,
                top: `${graph.chapterBandHeight}px`,
                width: `${slice.width}px`,
                height: `${graph.height - graph.chapterBandHeight}px`
              }"
            >
              <div
                class="em-slice-header"
                :data-name-elided="nameElided(slice) ? 'true' : undefined"
                :style="{ maxWidth: `${slice.width - 8}px` }"
              >
                <!-- issue #194 — collapse THIS slice. A chevron rather than a click on the header,
                     because the header already opens the drill-down and stealing that click would
                     trade one navigation problem for another. -->
                <button
                  type="button"
                  class="em-slice-collapse"
                  :data-collapsed="slice.collapsed ? 'true' : undefined"
                  :aria-expanded="slice.collapsed ? 'false' : 'true'"
                  :title="slice.collapsed ? `Expand ${labelOf(slice.descriptor)}` : `Collapse ${labelOf(slice.descriptor)}`"
                  @click.stop="toggleCollapsed(slice.name)"
                >
                  {{ slice.collapsed ? '›' : '‹' }}
                </button>
                <!-- #296 — focus THIS slice, without going via the toolbar.
                     Not a convenience: the slice name opens the host's drill-down, and in the
                     Bobcat console that is a MODAL drawer whose overlay then covers the toolbar.
                     "Select, then press Focus" is unreachable the moment the host reacts to the
                     selection, which was found by driving the real 106-slice canvas. Its own
                     control also makes the feature discoverable, which "select something first"
                     never was. -->
                <button
                  type="button"
                  class="em-slice-focus"
                  :data-focused="focus?.kind === 'slice' && focus.name === slice.name ? 'true' : undefined"
                  :title="`Focus ${labelOf(slice.descriptor)} and its neighbours`"
                  @click.stop="focusOn({ kind: 'slice', name: slice.name })"
                >
                  ⌖
                </button>
                <!-- bobcat#184 — what kind of thing triggers this slice, legible without reading. -->
                <svg
                  v-if="triggerIconFor(slice.descriptor)"
                  class="em-trigger-icon"
                  :data-kind="slice.descriptor.triggerKind"
                  viewBox="0 0 16 16"
                  role="img"
                  :aria-label="triggerTitleFor(slice.descriptor)"
                >
                  <title>{{ triggerTitleFor(slice.descriptor) }}</title>
                  <path :d="triggerIconFor(slice.descriptor) ?? undefined" />
                </svg>
                <!-- jasperfx#1298 — the cadence of a scheduled automation, beside the clock glyph. -->
                <span
                  v-if="scheduleFor(slice.descriptor)"
                  class="em-schedule"
                  data-testid="slice-schedule"
                  :title="`Fires ${scheduleFor(slice.descriptor)}`"
                  >{{ scheduleFor(slice.descriptor) }}</span
                >
                <button
                  class="em-slice-name"
                  type="button"
                  :title="sliceTitle(slice.descriptor)"
                  :data-elided="nameElided(slice) ? 'true' : undefined"
                  :aria-label="nameElided(slice) ? labelOf(slice.descriptor) : undefined"
                  :style="nameElided(slice) ? { width: `${slice.width - 8}px` } : undefined"
                  @click="selectSlice(slice.descriptor)"
                >
                  <template v-if="nameElided(slice)"></template>
                  <template v-else-if="sliceRouteFor(slice.descriptor)"
                    ><span class="em-route-method">{{
                      sliceRouteFor(slice.descriptor)!.method
                    }}</span
                    >{{ sliceRouteFor(slice.descriptor)!.path }}</template
                  >
                  <template v-else>{{ labelOf(slice.descriptor) }}</template>
                </button>
                <!-- bobcat#183 — the bound-specification count, verdict-tinted where the host gave
                     run evidence. `no spec` is deliberately spelled out rather than shown as 0: it is
                     the drift case, and it should read as a finding. -->
                <!-- A button, not a label: it names the specifications, so a reader clicks it
                     expecting to see them. It opens the drawer the slice name opens. -->
                <button
                  class="em-slice-specs"
                  type="button"
                  :data-outcome="outcomeFor(slice.name) ?? (specCountFor(slice.descriptor) === 0 ? 'none' : undefined)"
                  :data-count="specCountFor(slice.descriptor)"
                  :title="specTitleFor(slice.descriptor)"
                  @click="selectSlice(slice.descriptor)"
                >
                  {{ specLabelFor(slice.descriptor) }}
                </button>
                <!-- #296 — at `overview` the cards have no text at all, so the column's own name
                     and pattern are the only thing left saying what it is. Rendered always and
                     revealed by CSS, because a `v-if` on the level of detail would re-render the
                     graph on every notch of a pinch. -->
                <span v-if="slice.descriptor.pattern" class="em-slice-pattern">{{
                  slice.descriptor.pattern
                }}</span>
                <!-- jasperfx#1084 — a disagreement about a role with no card (Origin, TriggerKind, …). -->
                <span
                  v-if="headerDisagreements(slice.name).length > 0"
                  class="em-disagreement"
                  data-testid="slice-disagreement"
                  :data-count="headerDisagreements(slice.name).length"
                  :title="badgeTitle(headerDisagreements(slice.name))"
                  :aria-label="badgeTitle(headerDisagreements(slice.name))"
                />
                <!-- jasperfx#1299 — the model's questions about this slice's fields: a value with no source.
                     A muted "?" rather than a sticky, because it is a question, graded like prose. -->
                <span
                  v-if="questionCount(slice.name) > 0"
                  class="em-questions"
                  data-testid="slice-questions"
                  :data-count="questionCount(slice.name)"
                  :title="questionsTitle(slice.name)"
                  :aria-label="questionsTitle(slice.name)"
                  >?{{ questionCount(slice.name) > 1 ? questionCount(slice.name) : '' }}</span
                >
                <!-- jasperfx#1307 — the slice's Example Mapping questions: a person's, not the model's, so
                     the same "?" filled red. The cards themselves are in the wireframe lane; this is what
                     still says so when the cards have lost their text. -->
                <span
                  v-if="openQuestionCount(slice.descriptor) > 0"
                  class="em-open-questions"
                  data-testid="slice-open-questions"
                  :data-count="openQuestionCount(slice.descriptor)"
                  :title="openQuestionsTitle(slice.descriptor)"
                  :aria-label="openQuestionsTitle(slice.descriptor)"
                  >?{{ openQuestionCount(slice.descriptor) > 1 ? openQuestionCount(slice.descriptor) : '' }}</span
                >
                <!-- jasperfx#1307 — many rules on one slice. A muted signal, never a hotspot. -->
                <span
                  v-if="isSplitCandidate(slice.descriptor)"
                  class="em-split-candidate"
                  data-testid="slice-split-candidate"
                  :data-rules="ruleCountFor(slice.descriptor)"
                  :title="splitTitle(slice.descriptor)"
                  :aria-label="splitTitle(slice.descriptor)"
                  >split?</span
                >
              </div>
              <!-- jasperfx#1300 — the examples a slice's specifications state, under the lanes: one pill
                   each, its dot saying how it ran, its given / when / then on the tooltip and, on a click, in
                   the example panel below the canvas. Only where a bound specification carries a body, which
                   the layout made room for (`examplesHeight`); the verdict badge in the header is unchanged.
                   Scrolls inside its strip rather than growing the column, so a slice with twelve examples is
                   as tall as one with one. -->
              <!-- jasperfx#1307 — a slice with rules lists them in the same strip, each over the
                   specifications that claim it; the specifications that claim none come last. A rule the
                   descriptor raised a hotspot about says which (`data-finding`), and one the host has run
                   evidence for says where it stands (`data-verdict`). A slice with no rules is drawn
                   exactly as 0.19.0 drew it. -->
              <div
                v-if="
                  !slice.collapsed &&
                  graph.examplesHeight > 0 &&
                  (hasRules(slice.descriptor) || examplesFor(slice.descriptor).length > 0)
                "
                class="em-slice-examples"
                data-testid="slice-examples"
                :data-count="examplesFor(slice.descriptor).length"
                :data-rules="hasRules(slice.descriptor) ? ruleCountFor(slice.descriptor) : undefined"
                :style="{ height: `${graph.examplesHeight}px`, width: `${slice.width}px` }"
              >
                <template v-if="hasRules(slice.descriptor)">
                  <div
                    v-for="rule in rulesFor(slice.descriptor)"
                    :key="rule.key"
                    class="em-rule"
                    data-testid="slice-rule"
                    :data-rule="rule.text ?? undefined"
                    :data-declared="rule.declared === null ? undefined : String(rule.declared)"
                    :data-finding="rule.finding ?? undefined"
                    :data-verdict="rule.verdict ?? undefined"
                    :data-count="rule.examples.length"
                    :title="rule.title"
                  >
                    <span class="em-rule-text">{{ rule.text ?? 'No rule' }}</span>
                    <button
                      v-for="example in rule.examples"
                      :key="example.specification.identity"
                      type="button"
                      class="em-example"
                      :data-spec="example.specification.identity"
                      :data-status="example.status"
                      :data-outcome="sliceOutcomes?.[example.specification.identity] ?? undefined"
                      :aria-expanded="isOpenExample(slice.name, example.specification.identity) ? 'true' : 'false'"
                      :title="example.title"
                      @click.stop="toggleExample(slice.name, example.specification.identity)"
                    >
                      <span class="em-example-dot" aria-hidden="true" />
                      <span class="em-example-name">{{ example.name }}</span>
                    </button>
                  </div>
                </template>
                <button
                  v-for="example in hasRules(slice.descriptor) ? [] : examplesFor(slice.descriptor)"
                  :key="example.specification.identity"
                  type="button"
                  class="em-example"
                  :data-spec="example.specification.identity"
                  :data-status="example.status"
                  :data-outcome="sliceOutcomes?.[example.specification.identity] ?? undefined"
                  :aria-expanded="isOpenExample(slice.name, example.specification.identity) ? 'true' : 'false'"
                  :title="example.title"
                  @click.stop="toggleExample(slice.name, example.specification.identity)"
                >
                  <span class="em-example-dot" aria-hidden="true" />
                  <span class="em-example-name">{{ example.name }}</span>
                </button>
              </div>
            </div>

            <!-- bobcat#181 — the edges the descriptor already computes, which the canvas used to drop
                 on the floor. Behind the cards in DOM order and pointer-inert, so a line never eats a
                 card's click. Their colours are theme properties (see the README). -->
            <svg
              class="em-edges"
              :width="graph.width"
              :height="graph.height"
              :viewBox="`0 0 ${graph.width} ${graph.height}`"
              aria-hidden="true"
            >
              <!-- A marker cannot take the colour of the line it ends, so there is one per colour a line can
                   have. Sized in canvas pixels rather than in stroke widths, so a lit line's head does not swell
                   with its stroke. Every canvas on a page defines the same ids with the same look, so which
                   one the browser resolves an id to does not matter. -->
              <defs>
                <marker
                  id="em-arrow"
                  markerWidth="9"
                  markerHeight="9"
                  refX="8"
                  refY="4.5"
                  orient="auto"
                  markerUnits="userSpaceOnUse"
                >
                  <path class="em-arrow-head" d="M0,0 L9,4.5 L0,9 z" />
                </marker>
                <marker
                  id="em-arrow-lit"
                  markerWidth="11"
                  markerHeight="11"
                  refX="10"
                  refY="5.5"
                  orient="auto"
                  markerUnits="userSpaceOnUse"
                >
                  <path class="em-arrow-head" data-lit="true" d="M0,0 L11,5.5 L0,11 z" />
                </marker>
                <marker
                  v-for="kind in LINK_KINDS"
                  :id="`em-arrow-${kind}`"
                  :key="kind"
                  markerWidth="9"
                  markerHeight="9"
                  refX="8"
                  refY="4.5"
                  orient="auto"
                  markerUnits="userSpaceOnUse"
                >
                  <path class="em-arrow-head" :data-kind="kind" d="M0,0 L9,4.5 L0,9 z" />
                </marker>
              </defs>
              <polyline
                v-for="edge in graph.edges"
                :key="`${edge.fromId}->${edge.toId}`"
                class="em-edge"
                :data-from="edge.fromId"
                :data-to="edge.toId"
                :data-lit="litEdges.has(`${edge.fromId}->${edge.toId}`) ? 'true' : undefined"
                :data-dimmed="selection && !litEdges.has(`${edge.fromId}->${edge.toId}`) ? 'true' : undefined"
                :points="pointsFor(edge)"
                :marker-end="litEdges.has(`${edge.fromId}->${edge.toId}`) ? 'url(#em-arrow-lit)' : 'url(#em-arrow)'"
              />

              <!-- #295 — the cross-slice links, in their own <g> so the toolbar can hide the lot
                   without touching the intra-slice edges, which are a different kind of claim.
                   Dashed and coloured by kind, so a link never reads as one slice's own edge. -->
              <g v-if="linkMode !== 'none'" class="em-links" :data-mode="linkMode">
                <polyline
                  v-for="link in visibleLinks"
                  :key="`${link.fromElementId}=>${link.toElementId}`"
                  class="em-link"
                  :data-lit="litLinks.has(`${link.fromElementId}=>${link.toElementId}`) ? 'true' : undefined"
                  :data-dimmed="selection && !litLinks.has(`${link.fromElementId}=>${link.toElementId}`) ? 'true' : undefined"
                  :data-kind="link.kind"
                  :data-from="link.fromElementId"
                  :data-to="link.toElementId"
                  :data-from-slice="link.fromSlice"
                  :data-to-slice="link.toSlice"
                  :points="pointsFor(link)"
                  :marker-end="linkMarker(link)"
                />
              </g>
            </svg>

            <button
              v-for="node in graph.nodes"
              :key="node.id"
              class="em-card"
              type="button"
              :data-kind="node.element.kind"
              :data-lane="node.element.lane"
              :data-provenance="node.element.provenance ?? undefined"
              :data-hotspot-origin="hotspotFor(node)?.origin ?? undefined"
              :data-question="hotspotFor(node)?.isQuestion ? 'true' : undefined"
              :data-disagreement="cardDisagreements(node).length > 0 ? 'true' : undefined"
              :data-dimmed="dimmed(node.sliceName) ? 'true' : undefined"
              :data-selected="selection?.kind === 'element' && selection.id === node.id ? 'true' : undefined"
              :data-trail="trailState(node.id)"
              :data-tags="cardTags(node).length > 0 ? cardTags(node).join(' ') : undefined"
              :title="titleFor(node)"
              :style="{
                left: `${node.x}px`,
                top: `${node.y}px`,
                width: `${node.width}px`,
                height: `${node.height}px`,
                padding: `${CARD_PADDING_Y}px ${CARD_PADDING_X}px`,
                fontSize: `${LABEL_FONT_SIZE}px`,
                lineHeight: `${LABEL_LINE_HEIGHT}`,
                '--em-label-lines': MAX_LABEL_LINES,
                ...styleFor(node.element)
              }"
              @click="selectElement(node)"
            >
              <!-- The head line: the card's kind, named by the stylesheet from `data-caption` so the
                   card's text stays its label, with what else belongs on top beside it. A hotspot has
                   no kind name; its origin, over its text, already says what it is. -->
              <span
                class="em-card-head"
                :data-caption="node.element.kind === 'Hotspot' ? undefined : captionFor(node.element.kind)"
              >
                <!-- #295 — the origin chevron. A span rather than a nested <button>, which is
                     invalid inside one: the card's own click selects, and this one's stopPropagation
                     makes it jump instead. -->
                <span
                  v-if="originOf(node.id)"
                  class="em-origin"
                  role="button"
                  tabindex="0"
                  :title="`From ${originOf(node.id)!.slice} — click to jump there`"
                  @click.stop="jumpToOrigin(node.id)"
                  @keydown.enter.stop.prevent="jumpToOrigin(node.id)"
                  >◂ {{ originOf(node.id)!.slice }}</span
                >
                <!-- jasperfx#1298 — who triggers the slice, on its trigger card. -->
                <span
                  v-if="actorFor(node)"
                  class="em-actor"
                  data-testid="card-actor"
                  :title="actorTitle(sliceOf(node)!) ?? undefined"
                  >{{ actorFor(node) }}</span
                >
                <!-- jasperfx#1438 — what delivering this message has to survive, and the order it keeps.
                     Solid when declared (and confirmed, or not yet observed), outlined when only inferred
                     from the configuration, amber when the two disagree. The words are the badge's
                     accessible name and tooltip, so the glyph is never the only signal. -->
                <span
                  v-if="cardBadges(node)"
                  class="em-delivery"
                  data-testid="card-delivery"
                  :data-message-type="cardBadges(node)!.messageType"
                >
                  <span
                    v-if="cardBadges(node)!.delivery"
                    class="em-delivery-badge"
                    data-testid="delivery-badge"
                    role="img"
                    :data-guarantee="cardBadges(node)!.delivery!.guarantee"
                    :data-state="cardBadges(node)!.delivery!.state"
                    :aria-label="cardBadges(node)!.delivery!.label"
                    :title="cardBadges(node)!.delivery!.label"
                    >{{ cardBadges(node)!.delivery!.glyph }}</span
                  >
                  <span
                    v-if="cardBadges(node)!.ordering"
                    class="em-ordering-badge"
                    data-testid="ordering-badge"
                    role="img"
                    :data-ordering="cardBadges(node)!.ordering!.ordering"
                    :data-state="cardBadges(node)!.ordering!.state"
                    :aria-label="cardBadges(node)!.ordering!.label"
                    :title="cardBadges(node)!.ordering!.label"
                    >{{ cardBadges(node)!.ordering!.text }}</span
                  >
                </span>
                <!-- jasperfx#1084 — the sources disagree about what this card renders. Muted, because a
                     disagreement is often benign; the claims are on the card's tooltip. -->
                <span
                  v-if="cardDisagreements(node).length > 0"
                  class="em-disagreement"
                  data-testid="card-disagreement"
                  :data-count="cardDisagreements(node).length"
                  aria-hidden="true"
                />
              </span>
              <span
                v-if="$slots['card-badge'] && sliceOf(node)"
                class="em-card-badge"
                data-testid="card-badge"
              ><slot
                name="card-badge"
                :element="node.element"
                :slice="sliceOf(node)!"
                :slice-name="node.sliceName"
              /></span>
              <span v-if="hotspotFor(node)" class="em-hotspot">
                <span class="em-hotspot-origin">{{ originLabelFor(hotspotFor(node)!) }}</span>
                <template v-if="claimsFor(hotspotFor(node)!)">
                  <span v-if="hotspotFor(node)!.role" class="em-hotspot-role">{{
                    hotspotFor(node)!.role
                  }}</span>
                  <span class="em-hotspot-claim" data-claim="kept">
                    <span class="em-hotspot-rung">{{ claimsFor(hotspotFor(node)!)!.kept.provenance }}</span>
                    {{ claimsFor(hotspotFor(node)!)!.kept.value }}
                  </span>
                  <span class="em-hotspot-claim" data-claim="dropped">
                    <span class="em-hotspot-rung">{{
                      claimsFor(hotspotFor(node)!)!.dropped.provenance
                    }}</span>
                    {{ claimsFor(hotspotFor(node)!)!.dropped.value }}
                  </span>
                </template>
                <span v-else class="em-hotspot-text">{{ hotspotFor(node)!.text }}</span>
              </span>
              <span v-else-if="routeFor(node.element)" class="em-card-label"
                ><span class="em-route-method">{{ routeFor(node.element)!.method }}</span
                ><template
                  v-for="(segment, index) in segmentLabel(routeFor(node.element)!.path)"
                  :key="index"
                  >{{ segment }}<wbr /></template
              ></span>
              <span v-else class="em-card-label"
                ><template v-for="(segment, index) in segmentsFor(node.element)" :key="index"
                  >{{ segment }}<wbr /></template
              ></span>
              <!-- jasperfx#1297 — the consistency tags an event carries, as chips along the card's foot.
                   Chips rather than a lane per tag: an event belongs to several boundaries at once, and
                   a lane-per-tag canvas would draw it once per boundary. -->
              <span v-if="cardTags(node).length > 0" class="em-tags" data-testid="card-tags">
                <span v-for="tag in cardTags(node)" :key="tag" class="em-tag" :data-tag="tag">{{ tag }}</span>
              </span>
            </button>
            </div>
          </div>
        </div>
      </div>

      <!-- jasperfx#1297 — the consistency boundary of the selected command slice, as the dcb.events
           per-command table: what it reads (model or projection, by which tag, from which command member),
           the event types each read folds, and the query that results. Below the canvas, where the minimap
           sits, because a boundary is detail about ONE slice and a card is 72px tall. -->
      <section v-if="boundary" class="em-panel em-boundary" data-testid="consistency-boundary">
        <h4 class="em-panel-title">Consistency boundary — {{ labelOf(selectedSlice!) }}</h4>
        <table class="em-boundary-reads">
          <thead>
            <tr>
              <th>Reads</th>
              <th>Folds</th>
              <th>By tag</th>
              <th>From</th>
            </tr>
          </thead>
          <tbody>
            <tr v-for="(read, index) in boundary.reads" :key="`${read.tag}-${index}`" class="em-boundary-read" :data-kind="read.kind">
              <td><span class="em-boundary-kind">{{ read.kind }}</span> {{ typeLabel(read.type) }}</td>
              <!-- jasperfx#1445: a read narrowed with .Of<…>() selects only those, whatever its model folds -->
              <td :data-narrowed="read.declared.length > 0 ? 'true' : undefined">{{
                read.declared.length > 0
                  ? `only ${read.declared.map(typeLabel).join(', ')}`
                  : read.folded.map(typeLabel).join(', ') || '—'
              }}</td>
              <td><span class="em-tag" :data-tag="read.tag">{{ read.tag }}</span></td>
              <td>{{ read.member ? `command.${read.member}` : 'by convention' }}</td>
            </tr>
          </tbody>
        </table>
        <div class="em-boundary-query" data-testid="boundary-query">
          <span class="em-panel-caption">Query</span>
          <code v-for="term in boundary.query" :key="term.tag" class="em-boundary-term" :data-tag="term.tag">{{ termText(term) }}</code>
        </div>
        <div v-if="boundary.untagged.length > 0" class="em-boundary-untagged" data-testid="boundary-untagged">
          <span class="em-panel-caption">Outside the boundary</span>
          {{ boundary.untagged.map(typeLabel).join(', ') }}
        </div>
        <div v-if="boundary.refusals.length > 0" class="em-boundary-refusals" data-testid="boundary-refusals">
          <span class="em-panel-caption">Refuses when</span>
          <span v-for="reason in boundary.refusals" :key="reason" class="em-refusal">{{ reason }}</span>
        </div>
      </section>

      <!-- jasperfx#1299 — the fields of the selected card's type. Pick one and the cards of the slice that
           carry it light up; a field nothing supplies is marked, from the model's own questions. -->
      <section v-if="selectedShape" class="em-panel em-fields" data-testid="field-panel">
        <h4 class="em-panel-title">Fields — {{ selectedNode!.element.label }}</h4>
        <ul class="em-field-list">
          <li
            v-for="field in selectedShape.fields ?? []"
            :key="field.name"
            class="em-field"
            :data-field="field.name"
            :data-selected="selectedField === field.name ? 'true' : undefined"
            :data-unmatched="selectedUnmatched.has(field.name) ? 'true' : undefined"
          >
            <button type="button" class="em-field-pick" :title="fieldTitle(field)" @click="pickField(field.name)">
              <span class="em-field-name">{{ fieldLabel(field) }}</span>
              <span v-if="field.identity" class="em-field-flag" data-flag="identity">id</span>
              <span v-if="field.tag && technical" class="em-tag" :data-tag="field.tag">{{ field.tag }}</span>
              <span v-if="field.generated" class="em-field-flag" data-flag="generated">generated</span>
              <span v-if="field.pii" class="em-field-flag" data-flag="pii">pii</span>
              <span v-if="field.mapping" class="em-field-mapping"
                >← {{ mappingLabel(descriptor, field.mapping) }}</span
              >
              <span v-if="selectedUnmatched.has(field.name)" class="em-field-unmatched" title="Nothing in the model supplies this field">?</span>
            </button>
          </li>
        </ul>
      </section>

      <!-- The example opened from its pill in a column's strip: its steps under their keywords, uncut. -->
      <section
        v-if="openExample"
        class="em-panel em-example-panel"
        data-testid="example-panel"
        :data-outcome="openExample.outcome ?? undefined"
      >
        <div class="em-example-head">
          <h4 class="em-panel-title">
            <span class="em-example-dot" aria-hidden="true" />
            Example — {{ openExample.name
            }}<span v-if="openExample.status !== 'Normal'" class="em-example-status">
              · {{ openExample.status.toLowerCase() }}</span
            >
          </h4>
          <span v-if="openExample.verdict" class="em-example-verdict">{{ openExample.verdict }}</span>
          <button
            type="button"
            class="em-panel-close"
            data-testid="example-panel-close"
            title="Close the example"
            aria-label="Close the example"
            @click="closeExample"
          >
            ×
          </button>
        </div>
        <p class="em-example-line">
          <span class="em-panel-caption">Slice</span>{{ labelOf(openExample.slice) }}
        </p>
        <p v-if="openExample.rule" class="em-example-line" data-testid="example-rule">
          <span class="em-panel-caption">Rule</span>{{ openExample.rule }}
        </p>
        <div v-if="openExample.groups.length > 0" class="em-gwt">
          <template v-for="(group, index) in openExample.groups" :key="index">
            <span class="em-gwt-key">{{ group.keyword }}</span>
            <ul class="em-gwt-steps">
              <li
                v-for="(step, stepIndex) in group.steps"
                :key="stepIndex"
                class="em-gwt-step"
                :data-keyword="step.keyword"
                :data-kind="step.kind"
              >
                {{ step.text }}
              </li>
            </ul>
          </template>
        </div>
        <p v-else class="em-example-line em-example-empty" data-testid="example-no-steps">
          No steps in the model: this specification is bound by its name alone.
        </p>
        <p v-if="openExample.note" class="em-example-line em-example-note">{{ openExample.note }}</p>
      </section>

      <!-- issue #296 — the same graph again, as rects, so a reader can see where they are on a
           canvas several screens wide. Outside the scroller deliberately: it is chrome over the
           canvas, not part of the thing being scrolled. -->
      <div v-if="showMinimap" class="em-minimap-holder">
        <EventModelMinimap
          :graph="graph"
          :zoom="zoom"
          :scroll="scrollState"
          :focused="focusedSlices"
          @goto="onMinimapGoto"
        />
      </div>
    </template>
  </div>
</template>

<style scoped>
.em-canvas {
  position: relative;
  width: 100%;
  /* jasperfx#1378 — both are the host's alone. Unset, the background stays transparent and the ink
     (every `currentColor` line, caption and outline on the canvas) inherits from the host, as before. */
  background: var(--em-canvas-bg, transparent);
  color: var(--em-ink);
}
/* The scroller, and the pan surface. Grab-to-drag because at 55% a 121-slice model is still
   several screens wide, and a horizontal scrollbar is a poor way to travel that. */
.em-viewport {
  width: 100%;
  overflow: auto;
  cursor: grab;
}
.em-viewport[data-panning='true'] {
  cursor: grabbing;
  user-select: none;
}
/* Scaled from its top-left, with its own box set to the scaled size — a transform does not change
   layout size, so without the explicit width/height the scroller would still think the canvas was
   its 100% self. */
.em-zoomed {
  transform-origin: 0 0;
}
.em-toolbar {
  display: flex;
  justify-content: flex-end;
  gap: 4px;
  padding: 4px 12px 0;
}

/* issue #194 — the filter bar. Same ink-and-opacity idiom as the zoom controls, so it reads as
   one toolbar in either host's theme rather than as a widget bolted on. */
/* Two columns: the group labels, lined up, then each group's chips wrapping in a row of their own,
   so a group never starts halfway along another's line. The search row spans both. */
.em-filterbar {
  display: grid;
  grid-template-columns: max-content minmax(0, 1fr);
  align-items: baseline;
  gap: 4px 8px;
  padding: 4px 12px 0;
  font-size: 11px;
  line-height: 16px;
}
.em-filter-top {
  grid-column: 1 / -1;
  display: flex;
  align-items: center;
  gap: 4px;
}
.em-filter-label {
  opacity: 0.55;
  cursor: default;
}
.em-filter-search {
  min-width: 120px;
  padding: 1px 6px;
  border: 1px solid currentColor;
  border-radius: 4px;
  background: transparent;
  color: inherit;
  font: inherit;
  font-size: 11px;
  line-height: 16px;
  opacity: 0.55;
}
.em-filter-search:focus {
  opacity: 1;
  outline: none;
}
.em-filter-domains {
  display: flex;
  flex-wrap: wrap;
  gap: 4px;
}
.em-filter-chip {
  padding: 1px 8px;
  border: 1px solid currentColor;
  border-radius: 999px;
  background: transparent;
  color: inherit;
  font: inherit;
  font-size: 11px;
  line-height: 16px;
  opacity: 0.55;
  cursor: pointer;
}
.em-filter-chip:hover {
  opacity: 1;
}
/* An active chip must read as ON at a glance (at 106 slices "slightly less faded" is not a
   state anyone can read), in a host theme the canvas does not know. So it does not invert: a
   `currentColor` fill drew its text in the colour of its own background. Full ink, a wash of
   its own colour, and a second ring drawn inside, so the chip keeps its width. */
.em-filter-chip[data-on='true'] {
  opacity: 1;
  background: color-mix(in srgb, currentColor 22%, transparent);
  box-shadow: inset 0 0 0 1px currentColor;
}
.em-filter-count {
  margin-left: auto;
  opacity: 0.55;
  font-variant-numeric: tabular-nums;
}
.em-filter-clear {
  padding: 1px 6px;
  border: 1px solid currentColor;
  border-radius: 4px;
  background: transparent;
  color: inherit;
  font: inherit;
  font-size: 11px;
  line-height: 16px;
  opacity: 0.55;
  cursor: pointer;
}
.em-filter-clear:hover {
  opacity: 1;
}

.em-slice-focus {
  flex: 0 0 auto;
  padding: 0 3px;
  border: none;
  background: transparent;
  color: inherit;
  font: inherit;
  font-size: 12px;
  line-height: 1;
  opacity: 0.35;
  cursor: pointer;
  pointer-events: auto;
}
.em-slice-focus:hover,
.em-slice-focus[data-focused='true'] {
  opacity: 1;
}
/* At `overview` the header is the slice's whole identity and the controls are three unreadable
   pixels each, so they go with the rest of the chrome. */
.em-viewport[data-lod='overview'] .em-slice-focus {
  display: none;
}

.em-slice-collapse {
  flex: 0 0 auto;
  padding: 0 3px;
  border: none;
  background: transparent;
  color: inherit;
  font: inherit;
  line-height: 1;
  opacity: 0.4;
  cursor: pointer;
}
.em-slice-collapse:hover {
  opacity: 1;
}
.em-zoom {
  min-width: 26px;
  padding: 1px 6px;
  border: 1px solid currentColor;
  border-radius: 4px;
  background: transparent;
  color: inherit;
  font: inherit;
  font-size: 11px;
  line-height: 16px;
  opacity: 0.55;
  cursor: pointer;
}
.em-zoom:hover:not(:disabled) {
  opacity: 1;
}
.em-zoom:disabled {
  opacity: 0.25;
  cursor: default;
}
.em-zoom-level {
  min-width: 44px;
}
/* Gap and padding are bound from layout.ts's canvas constants, which is what canvasSize measures
   the zoom wrapper with — the same anti-drift rule as the card's type scale. */
.em-scroll {
  display: flex;
}
.em-lane-gutter {
  position: relative;
  flex-grow: 0;
  flex-shrink: 0;
}
.em-lane-label {
  position: absolute;
  display: flex;
  align-items: center;
  font-size: 12px;
  font-weight: 600;
  opacity: 0.7;
}
/* #299 — a stream's caption, under its lane's. Smaller and indented: it names a row inside a
   band, and a caption at the lane's own weight would read as a fifth lane. */
.em-stream-row-label {
  position: absolute;
  display: flex;
  align-items: center;
  padding-left: 12px;
  font-size: 11px;
  font-weight: 500;
  opacity: 0.6;
}
.em-stream-row-label[data-unassigned] {
  opacity: 0.35;
}
.em-lane-label[data-split] {
  align-items: flex-start;
}
/* jasperfx#1333 — a lane or stream row with nothing drawn on it is a thin line. Its caption stays so
   the lane can be found, quieter than a lane that has cards. */
.em-lane-label[data-empty],
.em-stream-row-label[data-empty] {
  font-weight: 500;
  opacity: 0.4;
}
.em-lane-band[data-empty] {
  border-top-style: dashed;
}
.em-plot {
  position: relative;
  flex: 0 0 auto;
}
/* A lane is a faint tint of what it holds, under a hairline rule. The alpha is in the colours, not in
   `opacity` on the band, so the tint is not faded a second time. */
.em-lane-band {
  position: absolute;
  left: 0;
  border-top: 1px solid color-mix(in srgb, currentColor 12%, transparent);
  background: var(--_em-lane-tint, transparent);
}
.em-lane-band[data-lane='Wireframe'] {
  --_em-lane-tint: var(--em-lane-wireframe, var(--_em-lane-wireframe, rgba(120, 113, 108, 0.035)));
}
.em-lane-band[data-lane='Command'],
.em-lane-band[data-lane='ReadModel'] {
  --_em-lane-tint: var(--em-lane-command, var(--_em-lane-command, rgba(59, 130, 246, 0.03)));
}
.em-lane-band[data-lane='EventStream'] {
  --_em-lane-tint: var(--em-lane-event, var(--_em-lane-event, rgba(245, 159, 0, 0.045)));
}
/* An empty lane is a thin line with no tint. After the lanes' own rules, which it has to win over. */
.em-lane-band[data-empty] {
  --_em-lane-tint: transparent;
}
.em-stream-band {
  position: absolute;
  left: 0;
  pointer-events: none;
}
.em-stream-band[data-alt] {
  background: currentColor;
  opacity: 0.035;
}
/* #298 — the wide arrow over a chapter's slices. Clipped to an arrowhead on the right because the
   timeline runs left to right and the band is a span of it, not a box around it. A wash of the
   accent colour, with the chapter's name in small capitals in the accent itself.

   ⚠️ The alpha is in the FILL (color-mix), never `opacity` on the band. Opacity applies to the
   whole subtree, so the band's own name was painted at 10% too and could not be read: no child
   can be "at full strength on its own" inside a parent with opacity, whatever it sets. */
.em-chapter-band {
  position: absolute;
  display: flex;
  align-items: center;
  box-sizing: border-box;
  padding: 0 10px 2px 10px;
  border: none;
  background: color-mix(in srgb, var(--em-accent, var(--_em-accent, #4f46e5)) 12%, transparent);
  color: inherit;
  font: inherit;
  font-size: 11px;
  font-weight: 650;
  line-height: 1;
  text-align: left;
  cursor: pointer;
  clip-path: polygon(0 0, calc(100% - 10px) 0, 100% 50%, calc(100% - 10px) 100%, 0 100%);
  pointer-events: auto;
}
.em-chapter-band:hover,
.em-chapter-band[data-focused='true'] {
  background: color-mix(in srgb, var(--em-accent, var(--_em-accent, #4f46e5)) 24%, transparent);
}
.em-chapter-band[data-dimmed='true'] {
  background: color-mix(in srgb, var(--em-accent, var(--_em-accent, #4f46e5)) 5%, transparent);
}
.em-chapter-band[data-dimmed='true'] .em-chapter-name {
  opacity: 0.45;
}
.em-chapter-name {
  position: relative;
  color: var(--em-accent, var(--_em-accent, #4f46e5));
  letter-spacing: 0.06em;
  text-transform: uppercase;
  overflow: hidden;
  white-space: nowrap;
  text-overflow: ellipsis;
}
/* A band is a table-of-contents entry, so it is the one label that grows as everything else
   shrinks — at `overview` the chapter names are what the reader navigates by. */
.em-viewport[data-lod='overview'] .em-chapter-band {
  font-size: 24px;
}
/* The column's rule is faint, the column itself is not: the alpha is in the rule's colour, so the
   header in it (the slice's name, its counts) reads at full strength. As with the chapter band,
   `opacity` here would fade every child with it. */
.em-slice {
  position: absolute;
  top: 0;
  border-left: 1px dashed color-mix(in srgb, currentColor 45%, transparent);
  pointer-events: none;
}
.em-slice[data-outcome='failed'] {
  border-left-color: var(--em-status-failed, var(--_em-status-failed, #e5484d));
}
.em-slice[data-outcome='passed'] {
  border-left-color: var(--em-status-passed, var(--_em-status-passed, #46a758));
}
/* notRun IS the drift colour — a bound spec that has not run is a claim without evidence, and it
   should read that way on the canvas itself in every viewer, not only in a host's own chrome. */
.em-slice[data-outcome='notRun'] {
  border-left-color: var(--em-status-drift, var(--_em-status-drift, #e8930c));
}
/* The overlay itself stays pointer-inert so cards keep their clicks; the name is the one
   interactive part — the slice's drill-down handle. */
.em-slice-header {
  position: absolute;
  top: -2px;
  left: 4px;
  display: flex;
  align-items: center;
  gap: 6px;
}
.em-trigger-icon {
  flex: 0 0 auto;
  width: 12px;
  height: 12px;
  fill: none;
  stroke: currentColor;
  stroke-width: 1.3;
  stroke-linecap: round;
  stroke-linejoin: round;
  opacity: 0.6;
  pointer-events: auto;
}
.em-slice-name {
  /* flex-shrink with min-width: 0 is what lets the NAME give way to the badge rather than pushing
     it out of the column — the count is short and fixed, the name is not. */
  flex: 0 1 auto;
  min-width: 0;
  padding: 0;
  border: none;
  background: transparent;
  color: inherit;
  font: inherit;
  /* The 24px above a column's first card holds this one line; a second line would need a header
     strip in the layout, which would move every card down. */
  font-size: 15px;
  font-weight: 650;
  line-height: 18px;
  white-space: nowrap;
  /* A long slice name used to run across its neighbour's column. It now ends in an ellipsis
     inside its own column, with the full name on the title (#180). The max-width is what holds that
     at `overview` (jasperfx#1334): the header is a column there, and a flex item across a column is as
     wide as its unwrapped text unless something caps it, so `overflow` had nothing to cut. */
  max-width: 100%;
  overflow: hidden;
  text-overflow: ellipsis;
  cursor: pointer;
  pointer-events: auto;
}
.em-slice-name:hover {
  color: var(--em-accent, var(--_em-accent, #4f46e5));
}
.em-slice-specs {
  flex: 0 0 auto;
  padding: 0 5px;
  background: transparent;
  color: inherit;
  font: inherit;
  cursor: pointer;
  border: 1px solid currentColor;
  border-radius: 8px;
  font-size: 10px;
  line-height: 15px;
  opacity: 0.75;
  white-space: nowrap;
  pointer-events: auto;
}
.em-slice-specs[data-outcome='passed'] {
  color: var(--em-status-passed, var(--_em-status-passed, #46a758));
  opacity: 1;
}
.em-slice-specs[data-outcome='failed'] {
  color: var(--em-status-failed, var(--_em-status-failed, #e5484d));
  opacity: 1;
}
/* notRun and none share the drift colour on purpose: a claim with no evidence and a claim with
   nothing to produce evidence are the same problem at different stages. */
.em-slice-specs[data-outcome='notRun'],
.em-slice-specs[data-outcome='none'] {
  color: var(--em-status-drift, var(--_em-status-drift, #e8930c));
  opacity: 1;
}
/* jasperfx#703 — the ladder, as a SECOND channel. Fill colour is spoken for: it means the element
   KIND, and that agreement between viewers is the whole reason this package exists. So provenance
   rides a corner marker instead, and only the top rung gets one.

   Declared and Derived are deliberately left looking exactly as they did. An unattributed model
   reads Declared rather than absent, so fading it would fade most of a typical canvas — and the
   new information here is "production has SEEN this", not "this was only written down". */
.em-card[data-provenance='Observed']::after {
  content: '';
  position: absolute;
  top: 0;
  right: 0;
  border-width: 0 10px 10px 0;
  border-style: solid;
  border-color: transparent currentColor transparent transparent;
  opacity: 0.85;
}

/* jasperfx#704 — a source disagreement is a FINDING, not decoration, and it is worth more than the
   generic magenta sticky every other hotspot gets. A double outline in the hotspot colour reads as
   "two sources, one of them dropped" at a glance, and the two claims are on the tooltip. */
.em-card[data-hotspot-origin='SourceDisagreement'],
.em-card[data-hotspot-origin='SliceCollision'] {
  outline: 2px solid var(--em-finding, var(--_em-finding, #e91e63));
  outline-offset: 2px;
  font-weight: 600;
}

/* The edge layer fills the plot and never intercepts a pointer — the cards are the interactive
   things, and a line crossing one must not steal its click. */
.em-edges {
  position: absolute;
  top: 0;
  left: 0;
  overflow: visible;
  pointer-events: none;
}
/* An edge: one slice's own wiring, in a neutral grey. */
.em-edge {
  fill: none;
  stroke: var(--em-edge, var(--_em-edge, #8c919a));
  stroke-width: 1.9;
  stroke-linejoin: round;
}
.em-arrow-head {
  fill: var(--em-edge, var(--_em-edge, #8c919a));
}

/* #295 — cross-slice links: dashed, and coloured by kind, so a link never reads as one slice's own
   edge. The colour is set once per kind, as --_em-line, for the line and its arrowhead alike. */
.em-link {
  fill: none;
  stroke: var(--_em-line, var(--em-edge, var(--_em-edge, #8c919a)));
  stroke-width: 2;
  stroke-dasharray: 6 5;
  stroke-linejoin: round;
  opacity: 0.85;
}
.em-arrow-head[data-kind] {
  fill: var(--_em-line, var(--em-edge, var(--_em-edge, #8c919a)));
}
.em-link[data-kind='EventTriggers'],
.em-arrow-head[data-kind='EventTriggers'] {
  --_em-line: var(--em-link-event-triggers, var(--_em-link-event-triggers, #d97706));
}
.em-link[data-kind='MessageTriggers'],
.em-arrow-head[data-kind='MessageTriggers'] {
  --_em-line: var(--em-link-message-triggers, var(--_em-link-message-triggers, #7b5be4));
}
.em-link[data-kind='EventConsumed'],
.em-arrow-head[data-kind='EventConsumed'] {
  --_em-line: var(--em-link-event-consumed, var(--_em-link-event-consumed, #f29d0c));
}
.em-link[data-kind='ReadModelRead'],
.em-arrow-head[data-kind='ReadModelRead'] {
  --_em-line: var(--em-link-read-model-read, var(--_em-link-read-model-read, #2f9e5b));
}
/* A glyph per kind as well as a colour: an amber link and an orange one are hard to tell apart, and
   for some readers impossible. */
.em-link[data-kind='EventConsumed'] {
  stroke-dasharray: 1.5 4;
  stroke-linecap: round;
}
.em-link[data-kind='ReadModelRead'] {
  stroke-dasharray: 11 4;
}

/* The selection's lines: in the accent colour and thicker, while every other line fades. */
.em-edge[data-lit],
.em-link[data-lit] {
  stroke: var(--em-accent, var(--_em-accent, #4f46e5));
  stroke-width: 2.6;
  opacity: 1;
}
.em-arrow-head[data-lit] {
  fill: var(--em-accent, var(--_em-accent, #4f46e5));
}
.em-edge[data-dimmed],
.em-link[data-dimmed] {
  opacity: 0.18;
}

/* The host's badge, bottom right: the origin chevron holds the top left and a disagreement the top
   right. It takes the pointer so its own tooltip shows; a click on it still reaches the card, because
   it is inside the card's button. */
.em-card-badge {
  position: absolute;
  bottom: 2px;
  right: 4px;
  display: flex;
  gap: 2px;
  max-width: calc(100% - 8px);
  overflow: hidden;
  font-size: 9px;
  line-height: 1.1;
  white-space: nowrap;
}
.em-card-badge:empty {
  display: none;
}
/* The origin chevron. On the head line, right of the kind's name, small, and quiet until hovered —
   it is a navigation affordance on a card whose subject is its own label. */
.em-origin {
  min-width: 0;
  margin-left: auto;
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
  font-size: 9px;
  letter-spacing: 0;
  text-transform: none;
  opacity: 0.55;
  cursor: pointer;
}
/* jasperfx#1084 — a source disagreement, drawn on the card it disputes rather than as a sticky of its
   own. Muted on purpose: two sources naming one handler differently is often benign, and a canvas
   of red stickies taught operators to ignore every one of them. Last on the head line, at the card's
   top right; `currentColor` so it takes the card's own ink. The glyph is generated content so the card's
   text stays exactly its label; the claims are on the card's tooltip. */
.em-disagreement::before {
  content: '≠';
}
.em-disagreement {
  flex: 0 0 auto;
  margin-left: auto;
  font-size: 11px;
  font-weight: 600;
  line-height: 1;
  opacity: 0.6;
  pointer-events: none;
}
/* Pushed right by the origin or the actor before it, it sits beside them instead. */
.em-origin ~ .em-disagreement,
.em-actor ~ .em-disagreement {
  margin-left: 0;
}
.em-slice-header .em-disagreement {
  position: static;
  flex: 0 0 auto;
  pointer-events: auto;
  cursor: help;
}
.em-origin:hover,
.em-origin:focus-visible {
  opacity: 1;
  text-decoration: underline;
}
.em-viewport[data-lod='compact'] .em-origin,
.em-viewport[data-lod='overview'] .em-origin {
  display: none;
}

/* A card is a tint of its kind's colour, edged and inked in the same hue (mixed below from the kind's
   --em-kind-* colour), with its kind named on a head line over its label. Left-aligned
   and top-down, so the head line and the label read as one note. */
.em-card {
  position: absolute;
  display: flex;
  flex-direction: column;
  align-items: stretch;
  justify-content: flex-start;
  gap: 4px;
  box-sizing: border-box;
  /* jasperfx#1378 — a tint of the kind's colour (`--_em-card-kind`, set on the card by `styleFor`) over the card
     ground, inked and edged in the same hue mixed toward the card text. */
  --_em-card-fill: color-mix(in srgb, var(--_em-card-kind) var(--_em-card-tint, 16%), var(--em-card-ground, var(--_em-card-ground, #ffffff)));
  --_em-card-ink: color-mix(in srgb, var(--_em-card-kind) 25%, var(--em-card-text, var(--_em-card-text, #1f2933)));
  --_em-card-edge: color-mix(in srgb, var(--_em-card-kind) 75%, var(--em-card-text, var(--_em-card-text, #1f2933)));
  background: var(--_em-card-fill);
  color: var(--_em-card-ink);
  border-color: var(--_em-card-edge);
  border-radius: 10px;
  box-shadow: 0 1px 2px var(--em-card-shadow, var(--_em-card-shadow, rgba(17, 24, 39, 0.08)));
  font: inherit;
  font-weight: 600;
  text-align: left;
  cursor: pointer;
  overflow: hidden;
  /* padding, font-size and line-height come from layout.ts as inline style: the column width was
     computed from that type scale, and a stylesheet holding a second opinion about it is a
     clipped label with no traceable symptom (#180). */
}
/* A heavier edge under the pointer, drawn inside so nothing on the card moves. */
.em-card:hover {
  box-shadow:
    inset 0 0 0 0.75px var(--_em-card-edge),
    0 1px 2px var(--em-card-shadow, var(--_em-card-shadow, rgba(17, 24, 39, 0.08)));
}
/* The head line: a dot in the card's edge colour and the kind's name, then the origin chevron, the
   actor and a disagreement where the card has them. Its height is CARD_HEAD_HEIGHT less the gap. */
.em-card-head {
  display: flex;
  flex: 0 0 auto;
  align-items: center;
  gap: 6px;
  min-width: 0;
  height: 12px;
  font-size: 9.5px;
  font-weight: 700;
  line-height: 12px;
}
.em-card-head::before {
  content: attr(data-caption);
  flex: 0 0 auto;
  padding-left: 11px;
  background: radial-gradient(circle at 3.5px 50%, var(--_em-card-edge) 3.5px, transparent 4px) no-repeat;
  letter-spacing: 0.09em;
  text-transform: uppercase;
  white-space: nowrap;
}
/* A hotspot's head line has no name, and is gone when nothing else is on it. */
.em-card-head:not([data-caption]):empty {
  display: none;
}
.em-card-head:not([data-caption])::before {
  content: none;
}
/* Wrap at the `<wbr>` opportunities, then clamp — a name too long even for the widened column
   ends in an ellipsis with its full text on the card's tooltip, rather than being cut mid-glyph
   by `overflow: hidden` as it was before #180. `anywhere` is the backstop for the one segment
   that is itself wider than the cap. */
/* bobcat#178 — a hotspot card is a finding, laid out as one: what kind, then (for a source
   disagreement) the role and the two claims with their rungs, kept above dropped. Left-aligned
   and stacked, because a centred sentence is what made it read as a malformed events list. */
.em-hotspot {
  display: flex;
  flex-direction: column;
  align-items: flex-start;
  gap: 1px;
  width: 100%;
  text-align: left;
  overflow: hidden;
}
.em-hotspot-origin {
  font-size: 9px;
  font-weight: 700;
  letter-spacing: 0.6px;
  text-transform: uppercase;
  opacity: 0.9;
}
.em-hotspot-role {
  font-size: 11px;
  font-weight: 600;
}
.em-hotspot-claim {
  /* stretch + min-width: 0 is what actually makes the ellipsis appear: a column flex item is
     shrink-to-fit by default, so a long claim sizes to its text and gets cut by the card's
     overflow with no ellipsis to say it had been. */
  align-self: stretch;
  min-width: 0;
  font-size: 10px;
  line-height: 1.3;
  white-space: nowrap;
  overflow: hidden;
  text-overflow: ellipsis;
}
/* The dropped claim is stated, not hidden — it is half the finding — but it reads as the loser:
   struck through and faded, where the kept one carries full weight. */
.em-hotspot-claim[data-claim='dropped'] {
  opacity: 0.7;
  text-decoration: line-through;
}
.em-hotspot-rung {
  font-weight: 700;
}
.em-hotspot-rung::after {
  content: ' ·';
}
.em-hotspot-text {
  font-size: 11px;
  line-height: 1.25;
  overflow-wrap: anywhere;
  display: -webkit-box;
  -webkit-box-orient: vertical;
  -webkit-line-clamp: 3;
  line-clamp: 3;
  overflow: hidden;
}

/* The verb of a route, as a badge: three to seven characters of fixed vocabulary a reader
   recognises by shape, so it should not be competing with the path for the same line (#184). */
.em-route-method {
  display: inline-block;
  margin-right: 4px;
  padding: 0 4px;
  border-radius: 3px;
  border: 1px solid currentColor;
  font-size: 10px;
  font-weight: 700;
  letter-spacing: 0.3px;
  /* Outlined in the card's own ink rather than filled: the fill means the element KIND, and a
     badge that painted over it would be spending the one channel this package guards. */
  opacity: 0.75;
}
.em-card-label {
  display: -webkit-box;
  -webkit-box-orient: vertical;
  -webkit-line-clamp: var(--em-label-lines, 3);
  line-clamp: var(--em-label-lines, 3);
  overflow: hidden;
  overflow-wrap: anywhere;
}
.em-empty {
  padding: 24px;
  opacity: 0.6;
}
/* Only the sentence is quiet: faded as a whole, the clear button inside would fade twice. */
.em-no-match {
  display: flex;
  align-items: center;
  gap: 8px;
  margin: 0;
  padding: 24px;
}
.em-no-match-text {
  opacity: 0.6;
}

/* ------------------------------------------------------------------ #296: focus, LOD, minimap */

/* The breadcrumb sits at the LEFT of the toolbar and pushes the zoom controls right, because it
   is the answer to "where am I" and that question is read before any control is reached for. */
.em-crumbs {
  display: flex;
  align-items: center;
  gap: 3px;
  margin-right: auto;
  font-size: 11px;
  line-height: 16px;
}
.em-crumb {
  padding: 1px 4px;
  border: none;
  border-radius: 4px;
  background: transparent;
  color: inherit;
  font: inherit;
  font-size: 11px;
  opacity: 0.6;
  cursor: pointer;
}
.em-crumb:hover:not(:disabled) {
  opacity: 1;
}
/* The last crumb is where you already are — stated, not offered. */
.em-crumb[data-current='true'] {
  opacity: 1;
  font-weight: 600;
  cursor: default;
}
.em-crumb-sep {
  opacity: 0.4;
}
.em-focus-clear {
  min-width: 22px;
}

/* Under the canvas, right-aligned, in normal flow — deliberately NOT floated over a corner of it.
   The viewport has no height of its own: it grows to whatever the scaled canvas needs, and at the
   25% floor a 106-slice model is only ~140px tall. A 72px overlay in that corner covers half the
   plot, which is what the first cut of this did. A strip below it can never hide a card. */
.em-minimap-holder {
  display: flex;
  justify-content: flex-end;
  padding: 4px 12px 0;
  opacity: 0.8;
}
.em-minimap-holder:hover {
  opacity: 1;
}

/* Dimming, not hiding. A focused neighbourhood only means something against the rest of the model
   — hide the others and the reader has lost the very context the focus was supposed to give. The
   dimmed slices keep their clicks, so stepping sideways is still one press away. */
.em-card[data-dimmed='true'] {
  opacity: 0.16;
}
.em-slice[data-dimmed='true'] {
  opacity: 0.12;
}
.em-viewport[data-focused='true'] .em-edge:not([data-lit]) {
  opacity: 0.2;
}
/* The accent marks what the reader picked. */
.em-card[data-selected='true'] {
  outline: 2px solid var(--em-accent, var(--_em-accent, #4f46e5));
  outline-offset: 2px;
}
.em-slice[data-selected='true'] {
  border-left-style: solid;
  border-left-color: var(--em-accent, var(--_em-accent, #4f46e5));
}
.em-slice[data-selected='true'] .em-slice-name {
  color: var(--em-accent, var(--_em-accent, #4f46e5));
}

/* jasperfx#1300 — the examples strip under a column's lanes: one pill per bound specification with a
   body, its dot saying how it ran. The given / when / then are on the pill's tooltip and, on a click, in
   the example panel below the canvas: printed in the strip, a 112px strip held one or two examples and
   cut every line at the column's edge. Not cards: an example is prose about the slice, and giving it
   stickies would put a second element vocabulary on the canvas. It scrolls inside its fixed strip, and
   hides at the compact and overview levels along with the other text the cards lose there. */
.em-slice-examples {
  position: absolute;
  bottom: 0;
  left: 0;
  box-sizing: border-box;
  padding: 6px 6px 2px 8px;
  overflow-y: auto;
  overflow-x: hidden;
  border-top: 1px dotted color-mix(in srgb, currentColor 45%, transparent);
  background: var(--em-example-strip, var(--_em-example-strip, rgba(15, 23, 42, 0.02)));
  font-size: 10px;
  line-height: 14px;
  text-align: left;
  pointer-events: auto;
}
.em-example {
  display: flex;
  align-items: center;
  gap: 6px;
  box-sizing: border-box;
  max-width: 100%;
  height: 20px;
  margin: 0 0 4px;
  padding: 0 9px 0 7px;
  border: 1px solid var(--em-pill-edge, var(--_em-pill-edge, #d5d1c7));
  border-radius: 999px;
  background: var(--em-pill, var(--_em-pill, #ffffff));
  color: inherit;
  font: inherit;
  font-size: 12px;
  line-height: 18px;
  text-align: left;
  cursor: pointer;
}
/* A failed example is the one to look at: its pill takes a red tint, as well as its dot. */
.em-example[data-outcome='failed'] {
  background: color-mix(in srgb, var(--em-status-failed, var(--_em-status-failed, #e5484d)) 10%, transparent);
  border-color: color-mix(in srgb, var(--em-status-failed, var(--_em-status-failed, #e5484d)) 45%, transparent);
}
.em-example:hover {
  border-color: color-mix(in srgb, currentColor 55%, transparent);
}
.em-example[aria-expanded='true'] {
  border-color: currentColor;
  box-shadow: inset 0 0 0 1px currentColor;
}
/* The dot: filled green or red from the host's run evidence, a ring in the drift colour for not run (as
   the header counts it), and a plain ring where the host gave no evidence. */
.em-example-dot {
  flex: 0 0 auto;
  box-sizing: border-box;
  width: 9px;
  height: 9px;
  border: 1.5px solid var(--em-example-dot-ring, var(--_em-example-dot-ring, #c9cdd3));
  border-radius: 50%;
}
.em-example[data-outcome='passed'] .em-example-dot,
.em-example-panel[data-outcome='passed'] .em-example-dot {
  border-color: transparent;
  background: var(--em-status-passed, var(--_em-status-passed, #46a758));
}
.em-example[data-outcome='failed'] .em-example-dot,
.em-example-panel[data-outcome='failed'] .em-example-dot {
  border-color: transparent;
  background: var(--em-status-failed, var(--_em-status-failed, #e5484d));
}
.em-example[data-outcome='notRun'] .em-example-dot,
.em-example-panel[data-outcome='notRun'] .em-example-dot {
  border-color: var(--em-status-drift, var(--_em-status-drift, #e8930c));
}
.em-example-name {
  min-width: 0;
  overflow: hidden;
  white-space: nowrap;
  text-overflow: ellipsis;
}
/* A pending or informational example is written skipped, and reads muted for it. */
.em-example[data-status='Pending']::after,
.em-example[data-status='Informational']::after {
  content: '· ' attr(data-status);
  flex: 0 0 auto;
  font-size: 11px;
  opacity: 0.6;
}
.em-example[data-status='Pending'],
.em-example[data-status='Informational'] {
  opacity: 0.7;
}
.em-viewport[data-lod='compact'] .em-slice-examples,
.em-viewport[data-lod='overview'] .em-slice-examples {
  display: none;
}

/* jasperfx#1307 — a slice's rules in the same strip, each over the examples that claim it. A rule is a
   heading with a rail down its examples; the rail is the one thing that takes a colour, and only from the
   host's run evidence: green when every example under the rule passed, red when one failed. */
.em-rule {
  margin-bottom: 6px;
  padding-left: 5px;
  border-left: 2px solid currentColor;
  border-left-color: color-mix(in srgb, currentColor 35%, transparent);
}
.em-rule-text {
  display: block;
  overflow: hidden;
  font-weight: 700;
  white-space: nowrap;
  text-overflow: ellipsis;
}
.em-rule:not([data-rule]) .em-rule-text {
  font-weight: 400;
  font-style: italic;
  opacity: 0.6;
}
.em-rule .em-example {
  max-width: calc(100% - 4px);
  margin: 3px 0 4px 4px;
}
.em-rule[data-verdict='done'] {
  border-left-color: var(--em-status-passed, var(--_em-status-passed, #46a758));
}
.em-rule[data-verdict='inProgress'] {
  border-left-color: var(--em-status-failed, var(--_em-status-failed, #e5484d));
}
/* The two gaps the descriptor raises a hotspot for, marked where the rule is drawn rather than as a
   sticky: a rule with no example under it, and a rule only a specification claims. Magenta, because
   each IS a hotspot. */
.em-rule[data-finding] {
  border-left-color: var(--em-finding, var(--_em-finding, #e91e63));
}
.em-rule[data-finding] .em-rule-text::after {
  font-weight: 400;
  color: var(--em-finding, var(--_em-finding, #e91e63));
}
.em-rule[data-finding='UnclaimedRule'] .em-rule-text::after {
  content: ' · no examples';
}
.em-rule[data-finding='UndeclaredRule'] .em-rule-text::after {
  content: ' · not declared';
}
.em-rule[data-finding='UndeclaredRule'] {
  border-left-style: dashed;
}

/* The pattern, said once per column, as a pill. Invisible until `overview`, where the cards have no
   text, and on a Query slice: at detail a pill beside the name would leave a narrow column's name no
   room. */
.em-slice-pattern {
  display: none;
  flex: 0 0 auto;
  box-sizing: border-box;
  padding: 0 8px;
  border: 1px solid var(--em-pill-edge, var(--_em-pill-edge, #d5d1c7));
  border-radius: 999px;
  background: var(--em-pill, var(--_em-pill, #ffffff));
  color: var(--em-pill-ink, var(--_em-pill-ink, #61666f));
  font-size: 11px;
  font-weight: 560;
  line-height: 16px;
  /* Cut to the column like the name (jasperfx#1334). */
  max-width: 100%;
  overflow: hidden;
  white-space: nowrap;
  text-overflow: ellipsis;
}
/* jasperfx#1334 — a column too narrow for a few letters of its name draws none. The name keeps a box
   a line high and the column wide (set inline), so the hover that carries the full name still has
   something to land on. */
.em-slice-name[data-elided] {
  min-height: 1em;
}
/* Four classes, to outrank both the overview rule and the Query rule that show the pattern. */
.em-slice .em-slice-header[data-name-elided] .em-slice-pattern {
  display: none;
}

/* jasperfx#1003 — a Query slice is a read with no state change, drawn as its own column rather than
   folded into the View it reads. It is told apart by a channel the cards do not use: a faint
   read-model-green wash over the column and a dotted rule, with the pattern spelled out at every
   level of detail. Fill colour stays the element kind's. */
.em-slice[data-pattern='Query'] {
  border-left-style: dotted;
  border-left-color: color-mix(in srgb, var(--em-query-rule, var(--_em-query-rule, #7ed321)) 60%, transparent);
  background: var(--em-query-wash, var(--_em-query-wash, rgba(126, 211, 33, 0.06)));
}
.em-slice[data-pattern='Query'] .em-slice-pattern {
  display: inline;
}

/* jasperfx#1297 — a slice inside a Dynamic Consistency Boundary. The same channel the Query column uses,
   a rule and a wash, in the aggregate's pale yellow: the boundary is the thing the slice decides against,
   where the dotted green says what it reads. */
.em-slice[data-dcb='true'] {
  border-left-style: dotted;
  border-left-color: color-mix(in srgb, var(--em-dcb-rule, var(--_em-dcb-rule, #e0c84a)) 60%, transparent);
  background: var(--em-dcb-wash, var(--_em-dcb-wash, rgba(255, 242, 168, 0.12)));
}

/* jasperfx#1297 — tag chips along the foot of an event card. Outlined in the card's own ink, like the
   route badge, so the fill keeps meaning the element kind. */
.em-tags {
  position: absolute;
  bottom: 2px;
  left: 4px;
  right: 4px;
  display: flex;
  gap: 3px;
  overflow: hidden;
  white-space: nowrap;
  pointer-events: none;
}
.em-tag {
  display: inline-block;
  padding: 0 4px;
  border: 1px solid currentColor;
  border-radius: 999px;
  font-size: 9px;
  line-height: 1.3;
  opacity: 0.8;
}
/* A card with chips keeps its label clear of them. */
.em-card[data-tags] {
  padding-bottom: 16px !important;
}

/* jasperfx#1438 — a message's delivery guarantee and ordering, on the card's head line. A pill like a tag
   chip. Solid (the card's edge colour, filled) when declared; outlined when only inferred from the
   configuration; amber, the drift colour, when the declaration and the configuration disagree. The words
   are on the badge's tooltip and accessible name. */
.em-delivery {
  display: inline-flex;
  flex: 0 0 auto;
  gap: 2px;
  margin-left: auto;
  align-items: center;
}
.em-delivery ~ .em-disagreement {
  margin-left: 0;
}
.em-origin ~ .em-delivery,
.em-actor ~ .em-delivery {
  margin-left: 0;
}
.em-delivery-badge,
.em-ordering-badge {
  display: inline-block;
  padding: 0 4px;
  border: 1px solid currentColor;
  border-radius: 999px;
  font-size: 9px;
  font-weight: 650;
  line-height: 1.3;
  white-space: nowrap;
  cursor: help;
}
.em-delivery-badge[data-state='declared'],
.em-ordering-badge[data-state='declared'] {
  border-color: var(--_em-card-edge, currentColor);
  background: var(--_em-card-edge, currentColor);
  color: var(--em-card-ground, var(--_em-card-ground, #ffffff));
}
.em-delivery-badge[data-state='inferred'],
.em-ordering-badge[data-state='inferred'] {
  background: transparent;
}
.em-delivery-badge[data-state='disagreement'],
.em-ordering-badge[data-state='disagreement'] {
  border-color: var(--em-status-drift, var(--_em-status-drift, #e8930c));
  background: var(--em-status-drift, var(--_em-status-drift, #e8930c));
  /* Dark on the amber, in both palettes */
  color: var(--em-drift-ink, var(--_em-drift-ink, #1f2933));
}
/* FireAndForget's glyph is a dashed arrow; its pill is dashed too, so the "send and forget" reads at a glance. */
.em-delivery-badge[data-guarantee='FireAndForget'] {
  border-style: dashed;
}
.em-delivery-legend {
  display: flex;
  flex-wrap: wrap;
  gap: 4px 12px;
  align-items: center;
  margin: 4px 0;
  font-size: 11px;
  opacity: 0.85;
}
.em-delivery-legend-title {
  font-weight: 650;
}
.em-delivery-legend-entry {
  display: inline-flex;
  gap: 4px;
  align-items: center;
}
/* The legend sits outside any card, so "declared" there is drawn in the canvas ink. */
.em-delivery-legend .em-delivery-badge[data-state='declared'],
.em-delivery-legend .em-ordering-badge[data-state='declared'] {
  border-color: currentColor;
  background: currentColor;
}
.em-delivery-legend .em-delivery-badge[data-state='declared'] {
  color: var(--em-canvas-bg, var(--em-card-ground, var(--_em-card-ground, #ffffff)));
}
.em-delivery-legend .em-ordering-badge[data-state='declared'] {
  color: var(--em-canvas-bg, var(--em-card-ground, var(--_em-card-ground, #ffffff)));
}

/* jasperfx#1298 — a named screen: the trigger's tone, told apart by a double frame, since it is the
   wireframe the trigger happens on. The inner frame is the card's own edge colour, so a dark host sees
   it too. */
.em-card[data-kind='Screen'] {
  outline: 1px solid var(--em-screen-frame, var(--_em-screen-frame, #1f2933));
  outline-offset: -4px;
  border-style: solid;
}

/* jasperfx#1298 — the actor on the trigger card, on the head line right of the kind's name. */
.em-actor {
  min-width: 0;
  margin-left: auto;
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
  font-size: 9px;
  font-weight: 600;
  letter-spacing: 0;
  text-transform: none;
  opacity: 0.7;
  pointer-events: none;
}

/* jasperfx#1298 — the cadence on a scheduled automation's header, in the same voice as the spec badge. */
.em-schedule {
  flex: 0 0 auto;
  font-size: 10px;
  font-variant-numeric: tabular-nums;
  opacity: 0.7;
  white-space: nowrap;
  pointer-events: auto;
}

/* jasperfx#1299 — the model's questions about a slice's fields. A muted "?" in the header, not a sticky:
   a question graded like prose, and a canvas of magenta teaches people to ignore magenta. */
.em-questions {
  flex: 0 0 auto;
  padding: 0 4px;
  border: 1px solid currentColor;
  border-radius: 8px;
  font-size: 10px;
  font-weight: 700;
  line-height: 14px;
  opacity: 0.6;
  cursor: help;
  pointer-events: auto;
}

/* jasperfx#1307 — the slice's Example Mapping questions. The same "?" as the model's own questions about
   fields, filled red: these are a person's, asked out loud, and a slice with several is not ready. */
.em-open-questions {
  flex: 0 0 auto;
  padding: 0 4px;
  border: 1px solid var(--em-question, var(--_em-question, #d93025));
  border-radius: 8px;
  background: var(--em-question, var(--_em-question, #d93025));
  color: var(--em-question-ink, var(--_em-question-ink, #fff));
  font-size: 10px;
  font-weight: 700;
  line-height: 14px;
  cursor: help;
  pointer-events: auto;
}
/* Many rules on one slice. Muted on purpose: a suggestion to look, not a finding. */
.em-split-candidate {
  flex: 0 0 auto;
  padding: 0 4px;
  border: 1px dashed currentColor;
  border-radius: 8px;
  font-size: 10px;
  line-height: 14px;
  opacity: 0.6;
  cursor: help;
  pointer-events: auto;
}

/* jasperfx#1299 — a field's trail. The cards carrying the field come up; the rest of the slice falls back,
   less than a focus dims, because they are still the slice being read. */
.em-card[data-trail='on'] {
  outline: 2px dashed currentColor;
  outline-offset: 2px;
}
.em-card[data-trail='off'] {
  opacity: 0.35;
}

/* The two detail panels under the canvas (jasperfx#1297, #1299), in the minimap's idiom: normal flow,
   never floated over the plot. */
.em-panel {
  margin: 6px 12px 0;
  padding: 6px 10px;
  border: 1px solid currentColor;
  border-radius: 6px;
  font-size: 11px;
  line-height: 16px;
  opacity: 0.9;
}
.em-panel-title {
  margin: 0 0 4px;
  font-size: 11px;
  font-weight: 700;
  letter-spacing: 0.3px;
  text-transform: uppercase;
  opacity: 0.75;
}
.em-panel-caption {
  display: inline-block;
  margin-right: 6px;
  font-weight: 600;
  opacity: 0.7;
}

/* The example opened from its pill: a head line with its dot, how it ran and a close button, then its
   steps in a keyword column and a text column, the lines uncut. */
.em-example-head {
  display: flex;
  align-items: center;
  gap: 8px;
}
.em-example-head .em-panel-title {
  display: flex;
  flex: 1 1 auto;
  align-items: center;
  gap: 6px;
  min-width: 0;
  margin: 0;
}
.em-example-verdict {
  flex: 0 0 auto;
  font-weight: 700;
}
.em-example-panel[data-outcome='passed'] .em-example-verdict {
  color: var(--em-status-passed, var(--_em-status-passed, #46a758));
}
.em-example-panel[data-outcome='failed'] .em-example-verdict {
  color: var(--em-status-failed, var(--_em-status-failed, #e5484d));
}
.em-example-panel[data-outcome='notRun'] .em-example-verdict {
  color: var(--em-status-drift, var(--_em-status-drift, #e8930c));
}
.em-panel-close {
  flex: 0 0 auto;
  padding: 0 4px;
  border: none;
  background: transparent;
  color: inherit;
  font: inherit;
  font-size: 15px;
  line-height: 1;
  opacity: 0.6;
  cursor: pointer;
}
.em-panel-close:hover {
  opacity: 1;
}
.em-example-line {
  margin: 2px 0;
}
.em-example-empty,
.em-example-note {
  font-style: italic;
  opacity: 0.7;
}
.em-gwt {
  display: grid;
  grid-template-columns: 52px 1fr;
  gap: 4px 10px;
  margin: 6px 0 2px;
  font-size: 12px;
  line-height: 17px;
}
.em-gwt-key {
  padding-top: 1px;
  font-size: 10.5px;
  font-weight: 700;
  letter-spacing: 0.08em;
  text-transform: uppercase;
  opacity: 0.55;
}
.em-gwt-steps {
  margin: 0;
  padding: 0;
  list-style: none;
}
.em-boundary-reads {
  width: 100%;
  border-collapse: collapse;
  margin-bottom: 4px;
}
.em-boundary-reads th {
  text-align: left;
  font-weight: 600;
  opacity: 0.7;
  padding: 0 8px 2px 0;
}
.em-boundary-reads td {
  padding: 1px 8px 1px 0;
  vertical-align: top;
}
.em-boundary-kind {
  font-size: 9px;
  text-transform: uppercase;
  letter-spacing: 0.4px;
  opacity: 0.65;
  margin-right: 3px;
}
.em-boundary-query {
  display: flex;
  flex-wrap: wrap;
  gap: 4px 8px;
  align-items: baseline;
}
.em-boundary-term {
  font-size: 10px;
  padding: 0 4px;
  border-radius: 3px;
  background: color-mix(in srgb, currentColor 8%, transparent);
}
.em-boundary-untagged,
.em-boundary-refusals {
  margin-top: 3px;
}
.em-refusal {
  display: inline-block;
  margin-right: 6px;
  padding: 0 6px;
  border: 1px dashed currentColor;
  border-radius: 999px;
  font-size: 10px;
  opacity: 0.8;
}
.em-field-list {
  margin: 0;
  padding: 0;
  list-style: none;
  display: flex;
  flex-wrap: wrap;
  gap: 2px 10px;
}
.em-field-pick {
  display: inline-flex;
  align-items: center;
  gap: 4px;
  padding: 0 4px;
  border: 1px solid transparent;
  border-radius: 4px;
  background: transparent;
  color: inherit;
  font: inherit;
  font-size: 11px;
  cursor: pointer;
}
/* A long field name, usually a label in the domain's language, is cut short with an ellipsis rather than
   pushing the next fields out of the panel; the tooltip carries it whole, as a card's does. */
.em-field {
  min-width: 0;
  max-width: 100%;
}
.em-field-pick {
  max-width: 100%;
}
.em-field-name {
  min-width: 0;
  max-width: 48ch;
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}
.em-field-pick:hover {
  border-color: currentColor;
}
.em-field[data-selected='true'] .em-field-pick {
  border-color: currentColor;
  font-weight: 600;
}
.em-field-flag {
  padding: 0 3px;
  border-radius: 3px;
  font-size: 9px;
  text-transform: uppercase;
  letter-spacing: 0.3px;
  background: color-mix(in srgb, currentColor 12%, transparent);
}
.em-field-mapping {
  font-size: 10px;
  opacity: 0.7;
}
/* A field nothing supplies is the one the panel exists to show: the "?" is magenta, the hotspot colour,
   because this IS the hotspot — drawn where the field is rather than as a sticky. */
.em-field[data-unmatched='true'] .em-field-name {
  text-decoration: underline dotted;
}
.em-field-unmatched {
  color: var(--em-finding, var(--_em-finding, #e91e63));
  font-weight: 700;
}

/* jasperfx#1307 — an Example Mapping question is the red card: the hotspot's tone in red rather than
   magenta, with its question mark, so it reads as something to ask rather than something found.
   Important because the card's own tone arrives as inline style. */
.em-card[data-question='true'] {
  background: var(--em-question, var(--_em-question, #d93025)) !important;
  color: var(--em-question-ink, var(--_em-question-ink, #fff)) !important;
}
.em-card[data-question='true'] .em-hotspot-origin::before {
  content: '? ';
  font-weight: 800;
}

/* jasperfx#1308 — a hint somebody guessed and nobody has decided. A dotted outline in the hotspot colour:
   lighter than a violation's dashes, because nothing is wrong yet, only undecided. */
.em-card[data-hotspot-origin='InferredHint'] {
  outline: 2px dotted var(--em-finding, var(--_em-finding, #e91e63));
  outline-offset: 2px;
}

/* A pattern violation (jasperfx#1003) is a finding about the slice itself: a query that writes. A
   dashed outline in the hotspot colour sets it apart from a disagreement's double outline. */
.em-card[data-hotspot-origin='PatternViolation'] {
  outline: 2px dashed var(--em-finding, var(--_em-finding, #e91e63));
  outline-offset: 2px;
  font-weight: 600;
}

/* --- Level of detail -----------------------------------------------------------------------
   Everything below is CSS switching on one attribute, and that is the whole design (#296). A
   `v-if` per level would re-render 600 cards on every notch of a pinch, and — the part that
   actually matters — two consoles would each decide for themselves what "less" meant. An
   attribute set from the scale means they cannot disagree.

   `detail` (≥ 0.7) has no rules at all: it IS today's rendering, and saying so by omission is how
   it stays that way. */

/* compact (0.4–0.7): kind colour, short label, spec badge. The things that go are the ones a
   reader cannot resolve at this size anyway — a 12px glyph is four pixels of nothing, and a
   hotspot's sentence is a grey smear that still costs the card its whole box. */
.em-viewport[data-lod='compact'] .em-trigger-icon,
.em-viewport[data-lod='compact'] .em-route-method,
.em-viewport[data-lod='compact'] .em-hotspot-claim,
.em-viewport[data-lod='compact'] .em-hotspot-role,
.em-viewport[data-lod='compact'] .em-hotspot-text {
  display: none;
}
.em-viewport[data-lod='compact'] .em-card-label {
  -webkit-line-clamp: 1;
  line-clamp: 1;
}
/* The kind's name is a 9.5px caption, under 7px here: the tint says the kind. */
.em-viewport[data-lod='compact'] .em-card-head::before {
  display: none;
}

/* overview (< 0.4): a card is a colour block. At 25% a 13px label renders at three pixels — it is
   not small text, it is texture — so the kind colour is the only thing still carrying meaning, and
   the slice's own name and pattern say what the column is. */
/* #299 — the stream captions go at `overview`, and only the tint separates the rows. They cannot
   be counter-scaled the way a column name is: the gutter is 132px wide, which is 33px at the 25%
   floor, and a caption drawn big enough to read there would spill across the plot. */
.em-viewport[data-lod='overview'] .em-stream-row-label {
  display: none;
}
.em-viewport[data-lod='overview'] .em-card-label,
.em-viewport[data-lod='overview'] .em-hotspot,
.em-viewport[data-lod='overview'] .em-trigger-icon,
.em-viewport[data-lod='overview'] .em-slice-collapse,
.em-viewport[data-lod='overview'] .em-slice-specs {
  display: none;
}
.em-viewport[data-lod='overview'] .em-slice-pattern {
  display: inline;
}
/* A colour block in the kind's strongest colour: a pale tint is too faint to carry the kind alone. */
.em-viewport[data-lod='overview'] .em-card {
  background: var(--_em-card-edge);
}
.em-viewport[data-lod='overview'] .em-card-head {
  display: none;
}
/* Counter-scaled, and laid over the top of its own column rather than above it.
   The header is INSIDE the transform, so at the 25% floor an 11px name draws at under three
   pixels — texture, not text. 40px survives the scale at ~10px on screen, which is the whole
   point of the level: the column's name is the only thing left saying what it is.
   Over the column and not above it because there is only `CANVAS_PADDING` (12px, three at this
   scale) of room above the plot, and a label hoisted into it is simply clipped — which is what
   the first cut of this did on the 106-slice model. */
.em-viewport[data-lod='overview'] .em-slice-header {
  top: 0;
  left: 2px;
  flex-direction: column;
  align-items: flex-start;
  gap: 0;
}
.em-viewport[data-lod='overview'] .em-slice-name {
  font-size: 40px;
  line-height: 42px;
  font-weight: 650;
  opacity: 0.9;
}
/* The pill scaled with its text, so it still reads as one at the 25% floor. */
.em-viewport[data-lod='overview'] .em-slice-pattern {
  margin-top: 6px;
  padding: 0 18px;
  border-width: 3px;
  font-size: 28px;
  line-height: 40px;
}
</style>

<style>
/* jasperfx#1378 — the dark palette. Unscoped, because what switches it on is the HOST's markup: an
   ancestor with the `dark` class or `data-theme="dark"`, which a scoped selector cannot see.

   It sets the private `--_em-*` layer, never the public `--em-*` one. Every colour on the canvas reads
   `var(--em-x, var(--_em-x, <light value>))`, so a host's own `--em-*` wins in both palettes wherever it
   sets it (`:root`, an ancestor, the canvas), and with neither set the light value is what is drawn —
   which is why a light host renders exactly as it did. `palette.spec.ts` pins these values to
   `EVENT_MODEL_DARK_PALETTE`, `darkInkFor` and `EVENT_MODEL_THEME_TOKENS`.

   The block is written twice because a media query cannot share a rule with a selector list. */
:is(.dark, [data-theme='dark']) .em-canvas:not([data-em-theme]),
.em-canvas[data-em-theme='dark'] {
  color-scheme: dark;
  --_em-kind-trigger: #3A424D;
  --_em-kind-trigger-ink: #E6EDF3;
  --_em-kind-command: #4F8FCC;
  --_em-kind-command-ink: #0B1F33;
  --_em-kind-handler: #4F8FCC;
  --_em-kind-handler-ink: #0B1F33;
  --_em-kind-aggregate: #D8CA7A;
  --_em-kind-aggregate-ink: #1F2933;
  --_em-kind-event: #E0961F;
  --_em-kind-event-ink: #0B1F33;
  --_em-kind-message: #4F8FCC;
  --_em-kind-message-ink: #0B1F33;
  --_em-kind-projection: #6DB51C;
  --_em-kind-projection-ink: #0B1F33;
  --_em-kind-read-model: #6DB51C;
  --_em-kind-read-model-ink: #0B1F33;
  --_em-kind-external-system: #D79AB0;
  --_em-kind-external-system-ink: #0B1F33;
  --_em-kind-hotspot: #D81B60;
  --_em-kind-hotspot-ink: #FFFFFF;
  --_em-kind-screen: #3A424D;
  --_em-kind-screen-ink: #E6EDF3;
  --_em-kind-unknown: #8B949E;
  --_em-kind-unknown-ink: #0B1F33;
  --_em-status-passed: #5cc46e;
  --_em-status-failed: #f2676b;
  --_em-status-drift: #f0a63a;
  --_em-finding: #f0508a;
  --_em-question: #d93025;
  --_em-question-ink: #fff;
  --_em-query-rule: #6db51c;
  --_em-query-wash: rgba(109, 181, 28, 0.1);
  --_em-dcb-rule: #d8ca7a;
  --_em-dcb-wash: rgba(216, 202, 122, 0.1);
  --_em-screen-frame: #c9d1d9;
  --_em-example-strip: rgba(255, 255, 255, 0.015);
  --_em-pill: #1d1f23;
  --_em-pill-edge: #3a3e45;
  --_em-example-dot-ring: #50555e;
  --_em-edge: #6f757e;
  --_em-link-event-triggers: #f08a24;
  --_em-link-message-triggers: #9b84ff;
  --_em-link-event-consumed: #f5a524;
  --_em-link-read-model-read: #3fbf74;
  --_em-accent: #8f8aff;
  --_em-card-ground: #1d1f23;
  --_em-card-text: #e6edf3;
  --_em-card-shadow: rgba(0, 0, 0, 0.35);
  --_em-lane-wireframe: rgba(255, 255, 255, 0.02);
  --_em-lane-command: rgba(96, 165, 250, 0.04);
  --_em-lane-event: rgba(245, 165, 36, 0.045);
  --_em-pill-ink: #a3a8b0;
  --_em-drift-ink: #1f2933;
}
@media (prefers-color-scheme: dark) {
  .em-canvas[data-em-theme='auto'] {
    color-scheme: dark;
    --_em-kind-trigger: #3A424D;
    --_em-kind-trigger-ink: #E6EDF3;
    --_em-kind-command: #4F8FCC;
    --_em-kind-command-ink: #0B1F33;
    --_em-kind-handler: #4F8FCC;
    --_em-kind-handler-ink: #0B1F33;
    --_em-kind-aggregate: #D8CA7A;
    --_em-kind-aggregate-ink: #1F2933;
    --_em-kind-event: #E0961F;
    --_em-kind-event-ink: #0B1F33;
    --_em-kind-message: #4F8FCC;
    --_em-kind-message-ink: #0B1F33;
    --_em-kind-projection: #6DB51C;
    --_em-kind-projection-ink: #0B1F33;
    --_em-kind-read-model: #6DB51C;
    --_em-kind-read-model-ink: #0B1F33;
    --_em-kind-external-system: #D79AB0;
    --_em-kind-external-system-ink: #0B1F33;
    --_em-kind-hotspot: #D81B60;
    --_em-kind-hotspot-ink: #FFFFFF;
    --_em-kind-screen: #3A424D;
    --_em-kind-screen-ink: #E6EDF3;
    --_em-kind-unknown: #8B949E;
    --_em-kind-unknown-ink: #0B1F33;
    --_em-status-passed: #5cc46e;
    --_em-status-failed: #f2676b;
    --_em-status-drift: #f0a63a;
    --_em-finding: #f0508a;
    --_em-question: #d93025;
    --_em-question-ink: #fff;
    --_em-query-rule: #6db51c;
    --_em-query-wash: rgba(109, 181, 28, 0.1);
    --_em-dcb-rule: #d8ca7a;
    --_em-dcb-wash: rgba(216, 202, 122, 0.1);
    --_em-screen-frame: #c9d1d9;
    --_em-example-strip: rgba(255, 255, 255, 0.015);
    --_em-pill: #1d1f23;
    --_em-pill-edge: #3a3e45;
    --_em-example-dot-ring: #50555e;
    --_em-edge: #6f757e;
    --_em-link-event-triggers: #f08a24;
    --_em-link-message-triggers: #9b84ff;
    --_em-link-event-consumed: #f5a524;
    --_em-link-read-model-read: #3fbf74;
    --_em-accent: #8f8aff;
    --_em-card-ground: #1d1f23;
    --_em-card-text: #e6edf3;
    --_em-card-shadow: rgba(0, 0, 0, 0.35);
    --_em-lane-wireframe: rgba(255, 255, 255, 0.02);
    --_em-lane-command: rgba(96, 165, 250, 0.04);
    --_em-lane-event: rgba(245, 165, 36, 0.045);
    --_em-pill-ink: #a3a8b0;
    --_em-drift-ink: #1f2933;
  }
}
.em-canvas[data-em-theme='light'] {
  color-scheme: light;
}
</style>
