# @jasperfx/event-model-vue

Vue renderer for a `JasperFx.Events.EventModeling.EventModelDescriptor`. Issue #108.

One descriptor, one picture, in every viewer that draws one. **This package lives in the
`jasperfx` repository, beside the descriptor type it renders** — deliberately not inside either
console that consumes it.

That neutrality is the point. The renderer is consumed by Stoat's design-time canvas and by
CritterWatch's runtime canvas, and a shared component owned by one of its consumers acquires that
consumer's release cadence and licence question. Here it has neither: the package is MIT, it
versions with the descriptor whose shape it draws, and both consoles take it from npm by version.

> **Moved from `bobcat/src/Bobcat.EventModel.FrontEnd` (2026-09-17).** npm trusted publishing is
> bound to an org + repo + workflow filename, so the binding did not survive the move. The first
> publish from this home needs a one-time `NPM_TOKEN` bootstrap — see
> `.github/workflows/publish-event-model-vue.yml`.

## Why it renders a descriptor and not a lifecycle

CritterWatch's original `EventModelingView.vue` took its runtime `Lifecycle` model and transformed
it inside the component. That made it unshareable — the Bobcat console has no `Lifecycle`, and
CritterWatch has no Bobcat generator.

JasperFx.Events 2.54.0 (jasperfx#687) settled this upstream. `EventModelSliceDescriptor` carries
`Elements` and `Edges` as, in the contract's own words, "the rendering contract every viewer can
draw from without a second transform". So each producer adapts to the descriptor once —
`lifecycleToEventModel.ts` stays on the CritterWatch side, the Bobcat generator emits descriptors
directly (#106) — and this component stays common. The two surfaces now agree on a **published
type** rather than on a copied file, which is what actually guarantees identical rendering.

## Usage

```bash
npm install @jasperfx/event-model-vue
```

Published with provenance from `.github/workflows/publish-event-model-vue.yml` (npm Trusted
Publishing). Every consumer takes it from the registry by version — there is no `file:` link any
more, because no consumer lives in this repository.

```ts
import { EventModelView } from '@jasperfx/event-model-vue'
import '@jasperfx/event-model-vue/style.css'
```

```vue
<EventModelView
  :descriptor="model"
  :slice-outcomes="outcomes"
  @element-click="drillDown"
/>
```

`slice-outcomes` maps a specification identity (`{Feature}/{Scenario}`) to `passed` / `failed` /
`notRun`, which is the run evidence issue #107 puts on the wire. A slice no evidence names stays
unmarked rather than defaulting to green.

`vue` is the one peer dependency — a consumer supplies its own, because bundling a
second copy of Vue gives you two reactivity systems that cannot see each other.

## Delivery and ordering badges on a message (0.25.0, jasperfx#1438)

JasperFx 3.29 puts a message type's delivery guarantee and ordering on the model, `messages`: what a model
definition declared (`model.Message<T>().Delivery(…)`), and what the configuration delivers as built, inferred
from the endpoints a source such as Wolverine observed (`inferredGuarantee`, `inferredOrdering`, with a note
naming the weak end when the ends disagree). A `Message` or `Command` card for such a type carries two small
pills on its head line:

| delivery | glyph |
|----------|-------|
| AtMostOnce | `≤1` |
| AtLeastOnce | `≥1` |
| EffectivelyOnce | `=1` |
| FireAndForget | `⇢`, in a dashed pill |

| ordering | pill |
|----------|------|
| Unordered | none |
| Sequential | `1·2·3` |
| OrderedBy | `by CartId` |

A pill is **solid** (the card's edge colour) when the value was declared, and the configuration delivers it (or
more: a guarantee is a floor, except AtMostOnce, which any redelivery breaks; 0.25.1) or nothing was observed yet; **outlined** when nothing was declared and the value is inferred from the configuration;
**amber** (`--em-status-drift`, with `--em-drift-ink` for its text) when the declaration and the configuration
disagree, or the model carries a delivery disagreement about the message. The badge's tooltip and accessible name
say it in words: the declared value, the inferred value, and the weak endpoint, such as *Delivery of CartPublished:
declared at least once, but the configuration delivers fire and forget (the sender on rabbitmq://queue/carts is
buffered)*. The card's own tooltip carries the same lines, so a glyph is never the only signal.

The quiet default: a delivery badge shows only for a message that crosses a queue, a transport or a commit boundary
(something declared its guarantee, or a source observed an endpoint it goes through), and an ordering badge only
when the order is not Unordered. A message that stays in the process shows nothing. When any card carries a badge,
a legend row under the toolbar (`data-testid="delivery-legend"`) says what the glyphs and the three styles mean. A
model without `messages` draws exactly as before, and the badges change no geometry. Message cards belong to the
implementation view; a command card shows its badges in the behaviour view too.

`badgesFor(model, element)` is the pure function behind the pills, exported with `messageDeliveryFor`,
`hasDeliveryBadges`, `inferredKeepsGuarantee`, `inferredKeepsOrdering`, `DELIVERY_GLYPH`, `DELIVERY_TEXT` and
`SEQUENTIAL_GLYPH`, for a host that draws the same facts elsewhere.

## The filter bar: labelled groups, and an active chip you can read (0.24.0, jasperfx#1387)

The chips follow different orders: domains A to Z, chapters and actors in the order of the board, the status
chips fixed. In one unlabelled stream they read as one shuffled list, a name that is both a domain and a chapter
showed up twice with nothing to say why, and a group that did not fit beside the one before it left that line
half empty.

- **Each kind of chip is a labelled row: Domain, Chapter, Actor, Show.** The labels line up in a column of
  their own and each group's chips wrap within their row. A group the model has no chips for has no row. The
  search, the slice count and clear share the first row.
- Each row is a `role="group"` named by its label (`aria-label="Domain"` and so on); the visible label is
  `aria-hidden`, so a screen reader reads the name once. Hovering a label says how its chips are ordered.
- **An active chip keeps its text readable in any host theme.** It was filled with `currentColor`, the colour
  of its own text, so it showed as a blank pill. It now draws at full strength on a wash of its own colour,
  with a second ring inside its border, so it keeps its width.
- Markup a host's tests may use is unchanged: the chips keep their classes and `data-domain`, `data-chapter`,
  `data-actor` and `data-testid` attributes. New are `.em-filter-top` (the search row), `.em-filter-label`
  and `.em-filter-status` (the Show row).
- **A filter that matches nothing keeps its controls.** The canvas used to give way to "No slices to render",
  taking the toolbar and the filter bar with it, so the reader lost the search box and chips that had
  emptied it. Now only the canvas gives way, to "No slice matches the filter." with a **clear filter**
  button (`data-testid="event-model-no-match"`). A model with no slices at all still shows the
  `event-model-empty` state, with nothing to filter.

## Behaviour and implementation views: the board with or without how the code does it (0.24.0, jasperfx#1388)

A descriptor an application derives from its code draws what the code does: a command reaches its events
through its handler, which also writes the aggregate; events reach a read model through its projection; a
handler sends messages on. A developer wants that. A domain expert reading the board wants screens,
commands, events and read models. **The toolbar button switches between the two views.** Its label names
what a click does: **Hide implementation** in the implementation view, the canvas as it always was and still
the default, and **Show implementation** in the behaviour view. The button has no pressed state.

- **The behaviour view draws no card of `TECHNICAL_KINDS`**: Handler, Aggregate, Message and Projection. A
  hidden card is blended out, not taken away. **Every slice stays as wide as the implementation view draws
  it**, so its name stays as readable and no slice moves sideways when the view flips: a command column three
  cards wide (command, handler, aggregate) stays three cards wide, with the command at its left edge. A lane
  left with nothing drawn is a thin line. Stream rows still follow the slices' aggregates: an event stays on
  its aggregate's row, and the row's caption names it.
- **Arrows pass through the hidden cards.** A path through them is drawn as one arrow between the cards at
  its ends: Event → Projection → ReadModel as Event → ReadModel, Command → Handler → Event as Command → Event.
  A path that ends at a hidden card (Handler → Aggregate) draws nothing. Arrows keep the descriptor's order,
  each pair is drawn once, and a loop among hidden cards is followed once.
- **A query's hidden handler answers its screen.** The descriptor draws a `Query` slice as the code runs it,
  Trigger → Handler ← ReadModel; the behaviour view draws ReadModel → Trigger, the arrow the descriptor itself
  draws for a query with no handler. Only a screen or a trigger a caller starts is answered, in a `Query`
  slice only, never an external system or an automation.
- **Consistency tags and boundaries are implementation too.** In the behaviour view an event card carries no
  tag chips, a DCB column no rule and wash, the Fields panel no tag on a field, and selecting the slice shows
  no Consistency boundary panel.
- A link between slices whose end is a hidden card (a `MessageTriggers` link leaves a Message card) is not
  drawn, as one into a hidden slice is not. Focus neighbourhoods still follow every link.
- A selected card the behaviour view hides hands the selection to its slice, and a `SourceDisagreement` about a
  hidden card (`HandlerType`, `AggregateTypes`, `PublishedMessages`, `ProjectionTypes`) badges the slice
  header instead.

For a host:

- **`technical-detail`** (default `true`, the implementation view) is the starting view. A viewport a link
  carried wins over it, and a later change flips the canvas.
- **`viewport-change` reports `technicalDetail`**, and `viewportToQuery` writes `view=behaviour` for the
  behaviour view and nothing for the implementation view, so every older link reads as before.
  `viewportFromQuery` reads `view=behaviour` and `view=implementation`. A host that mirrors the viewport into
  its URL clears `view` when `technicalDetail` is not `false`, as it clears `focus` and `sel`.
- The button is `data-testid="implementation-toggle"`, for a host's own tests.
- The layout takes **`hiddenKinds`** (empty by default), as it takes `hiddenSlices`; it never learns what
  "implementation" means. `streamRowPlan` takes it too, so a hidden message leaves no unlabelled row behind, and
  `placeDisagreements` takes it as an optional second argument.
- New exports: `TECHNICAL_KINDS` and `bridgedEdges(slice, hiddenKinds)`, the slice's edges as the layout
  draws them with those kinds hidden, which is the descriptor's own list when nothing is hidden.

## An example is a pill, its steps in a panel (0.24.0, jasperfx#1389)

The examples strip under a column printed each example's given / when / then lines. A 112px strip held one or
two examples that way, and cut every line at the column's edge.

- **Each example is a pill** (`button.em-example`): a dot and the scenario name, the name cut to the column. The
  dot says how the example ran, from `sliceOutcomes`: filled in the passed colour for passed and in the failed
  colour for failed, a ring in the drift colour for not run (the colour the header gives not run), a plain ring
  where the host gave no evidence. A failed example's pill takes a wash of the failed colour as well. The pill's
  colours are theme properties: `--em-pill`, `--em-pill-edge`, `--em-example-strip` and
  `--em-example-dot-ring`, with `--em-status-passed`, `--em-status-failed` and `--em-status-drift` for the dot. A pending or informational one reads muted, with
  its status after the name. Under a rule, the pills sit under the rule's heading as the blocks did.
- **The given / when / then are on the pill's tooltip, and in a panel below the canvas on a click**
  (`data-testid="example-panel"`), beside the Fields and Consistency boundary panels: the example's name and
  status, how it ran, its slice and the rule it claims, then its steps under GIVEN / WHEN / THEN with the lines
  uncut (`.em-gwt-step`, with `data-keyword` and `data-kind`), and its note. A specification bound by its name
  alone says so. The lines go by the model's labels, as the strip's did.
- **A second click of the pill closes the panel**, and so do its × and Esc (Esc closes the panel before it
  steps out of a focus or a selection). Clicking another pill shows that example instead. The open pill has
  `aria-expanded="true"` and a ring in the ink colour.
- **Opening an example selects nothing and emits nothing.** It is the reader's own business: in a host whose
  answer to a selected slice is a drawer over the canvas, opening an example must not open the drawer.
- Markup a host's tests may use: `.em-example` keeps `data-spec`, `data-status` and now `data-outcome` in every
  strip, not only under a rule; `.em-example-name` is unchanged. The strip no longer holds `.em-step` lines.

## Lines: a colour per link, and the selection's lines lit (0.24.0, jasperfx#1390)

Every line was drawn in the host's text colour, so a board read as boxes joined by threads that all looked the
same. Now the lines carry the reading.

**An edge inside a slice is a neutral grey line, 1.9px. A link between slices is dashed, 2px, and coloured by
kind**, its arrowhead too: `EventTriggers` orange, `MessageTriggers` violet, `EventConsumed` amber,
`ReadModelRead` green. `EventConsumed` stays dotted and `ReadModelRead` long-dashed, so the kinds still differ
for a reader who cannot tell amber from orange.

**Selecting a card lights its lines** in `--em-accent`, 2.6px, with an accent arrowhead, and fades every other
line to 18%. An edge lights when it touches the selected card, or, for a selected slice, when it belongs to the
slice. A link lights by slice, as it has since 0.11.0, because its ends are seldom the card the reader clicked.
With nothing selected no line is lit or faded.

- Lines carry `data-lit` and `data-dimmed`. The arrowheads are markers `em-arrow` (an edge), `em-arrow-lit`
  and one `em-arrow-<kind>` per link kind; a link of a kind this version does not know takes `em-arrow`.
- Markers are sized in canvas pixels, so a lit line's head does not grow with its stroke.
- The colours are theme properties, each with a dark value: `--em-edge` for an edge, `--em-link-event-triggers`,
  `--em-link-message-triggers`, `--em-link-event-consumed` and `--em-link-read-model-read` for the links, and
  `--em-accent` for the selection (see Theming).

## Cards and board: a tint of each kind's colour, and the board around them (0.24.0, jasperfx#1391)

The canvas had one flat fill per kind, so a board read as a field of same-looking boxes. Now the kinds carry the
reading.

**A card is a tint of its kind's colour**, edged and inked in the same hue, with a rounded corner and a light
shadow. A head line above the label names the kind (COMMAND, EVENT, READ MODEL …) beside a dot in the edge
colour; the origin chevron, the actor and a disagreement badge sit on that line, to its right.

- **The tint is mixed from the kind's theme colour** (`--em-kind-<kind>`, see Theming): the fill takes 16% of it
  over `--em-card-ground`, the ink 25% and the edge 75% of it toward `--em-card-text`. A host or the dark palette
  that recolours a kind recolours its tint with it, and every ink stays at WCAG AA on its fill in both palettes.
  The card carries its kind's colour as `--_em-card-kind`, and `.em-card` still paints `--_em-card-fill`,
  `--_em-card-ink` and `--_em-card-edge`. `EVENT_MODEL_PALETTE`, `colorFor` and `inkFor` are unchanged, and the
  minimap still draws each kind's full colour.
- **`--em-kind-<kind>-ink` no longer paints a card.** It is the ink for a full fill of the kind's colour, which no
  card has now. A host that set a kind's ink to colour its cards' text sets `--em-card-text` instead, the one
  text colour every card's ink is mixed toward.
- An outlined kind (handler, projection) takes no tint: its fill is the plain card ground, edged in 2px of its
  colour. A message takes the command's colour and a dashed edge, as before, and a question is still the solid
  red card.
- The head line is drawn by CSS from `data-caption` on `.em-card-head` (`captionFor(kind)`, exported), so a
  card's text is still its label alone. A hotspot card has no caption.
- **A label wraps to two lines, not three**, because the head line takes the room of the third. A label too long
  for two lines at the widest card ends in an ellipsis; the card's tooltip carries the full name.
  `MAX_LABEL_LINES` is 2, and the card height and padding are unchanged.
- The selected card's ring is `--em-accent`, and the card's shadow `--em-card-shadow`.

**The board around them:**

- **A lane is a faint tint of what it holds:** the wireframe lane grey, the command and read-model lanes blue,
  the event lane amber. The tints are theme properties, `--em-lane-wireframe`, `--em-lane-command` and
  `--em-lane-event`; an empty lane has none and stays a thin line. The Query and DCB column rules are softened
  to 60% of their colour.
- **A chapter band is a wash of the accent colour**, with the chapter's name in small capitals in the accent
  itself. The wash follows `--em-accent`, so a host that overrides the accent recolours the bands too.
- **A slice's name reads at full strength, at 15px.** The column used to fade itself to 45%, and with it its
  header. Now only its rule is faint, and the name turns the accent colour under the pointer or when the
  slice is selected; a selected slice's rule is an accent line. The name still fits the 24px above a column's
  first card, so no card moves.
- **The pattern is a pill** in `--em-pill`, `--em-pill-edge` and `--em-pill-ink`. It shows where it did: at the
  overview level, and on a Query slice. A pill beside the name at every level would need a header strip in the
  layout, which would move every card down.

## Theming: custom properties and a dark palette (jasperfx#1378)

Every colour the canvas draws is a CSS custom property, with today's value as its default, so **a light
host renders exactly as before**. A host recolours the canvas by setting a property anywhere above it
(`:root`, a wrapper, or the component itself), and its value wins over both palettes.

**Turning the dark palette on.** With no `theme` prop the canvas follows the host: it switches to the
dark palette when an ancestor has the `dark` class or `data-theme="dark"`. That is the convention Bobcat's
console, critterstack, Element Plus, VitePress and Tailwind use. The optional `theme` prop overrides that:

```vue
<EventModelView :descriptor="model" />                <!-- follows html.dark / data-theme="dark" -->
<EventModelView :descriptor="model" theme="auto" />   <!-- follows prefers-color-scheme -->
<EventModelView :descriptor="model" theme="light" />  <!-- a light island on a dark page -->
<EventModelView :descriptor="model" theme="dark" />
```

The prop is written to the root element as `data-em-theme`, and is absent when the prop is.
`prefers-color-scheme` is used only with `theme="auto"`, so a light-only host on a dark operating
system keeps the light canvas.

**Kind colours.** A card is a tint of `--em-kind-<kind>` (see Cards and board, 0.24.0), where the kind is
in kebab case (`kindToken`). The minimap draws the same colours in full. `--em-kind-<kind>-ink` is the ink
for a full fill of that colour (`kindInkVar`); no card has a full fill since 0.24.0, so the canvas paints
nothing with it, and it stays for a host that draws a kind's full colour itself.

| kind | fill property | light fill / ink | dark fill / ink |
|------|---------------|------------------|-----------------|
| Trigger | `--em-kind-trigger` | `#FFFFFF` / `#1F2933` | `#3A424D` / `#E6EDF3` |
| Command | `--em-kind-command` | `#5B9BD5` / `#0B1F33` | `#4F8FCC` / `#0B1F33` |
| Handler | `--em-kind-handler` | `#5B9BD5` / `#0B1F33` | `#4F8FCC` / `#0B1F33` |
| Aggregate | `--em-kind-aggregate` | `#FFF2A8` / `#1F2933` | `#D8CA7A` / `#1F2933` |
| Event | `--em-kind-event` | `#F5A623` / `#0B1F33` | `#E0961F` / `#0B1F33` |
| Message | `--em-kind-message` | `#5B9BD5` / `#0B1F33` | `#4F8FCC` / `#0B1F33` |
| Projection | `--em-kind-projection` | `#7ED321` / `#0B1F33` | `#6DB51C` / `#0B1F33` |
| ReadModel | `--em-kind-read-model` | `#7ED321` / `#0B1F33` | `#6DB51C` / `#0B1F33` |
| ExternalSystem | `--em-kind-external-system` | `#F8BBD0` / `#0B1F33` | `#D79AB0` / `#0B1F33` |
| Hotspot | `--em-kind-hotspot` | `#E91E63` / `#0B1F33` | `#D81B60` / `#FFFFFF` |
| Screen | `--em-kind-screen` | `#FFFFFF` / `#1F2933` | `#3A424D` / `#E6EDF3` |
| a kind this package does not know | `--em-kind-unknown` | `#CCCCCC` / `#0B1F33` | `#8B949E` / `#0B1F33` |

The dark palette keeps the same hues and groups kinds by colour exactly as the light one does, so a
command and its handler still share a blue. It is dimmed so a white trigger does not glare off a dark
page, and every sticky's ink is at WCAG AA (4.5:1) or better. `theme.spec.ts` pins all of this.

**Everything else.**

| property | light | dark | paints |
|----------|-------|------|--------|
| `--em-status-passed` | `#46a758` | `#5cc46e` | a passing slice, spec badge, rule or example |
| `--em-status-failed` | `#e5484d` | `#f2676b` | a failing slice, spec badge, rule or example |
| `--em-status-drift` | `#e8930c` | `#f0a63a` | a specification that has not run, or a slice with none |
| `--em-finding` | `#e91e63` | `#f0508a` | outlines and marks for disagreements, collisions, inferred hints, pattern violations, rule findings and unsupplied fields |
| `--em-question` | `#d93025` | `#d93025` | an Example Mapping question: the red card and the header count |
| `--em-question-ink` | `#fff` | `#fff` | the text on a question |
| `--em-query-rule` | `#7ed321` | `#6db51c` | a Query column's dotted rule |
| `--em-query-wash` | `rgba(126, 211, 33, 0.06)` | `rgba(109, 181, 28, 0.1)` | a Query column's wash |
| `--em-dcb-rule` | `#e0c84a` | `#d8ca7a` | the dotted rule of a column inside a consistency boundary |
| `--em-dcb-wash` | `rgba(255, 242, 168, 0.12)` | `rgba(216, 202, 122, 0.1)` | the wash over such a column |
| `--em-screen-frame` | `#1f2933` | `#c9d1d9` | a Screen card's inner frame |
| `--em-example-strip` | `rgba(15, 23, 42, 0.02)` | `rgba(255, 255, 255, 0.015)` | the wash under the example pills of a column |
| `--em-pill` | `#ffffff` | `#1d1f23` | the fill of a pill |
| `--em-pill-edge` | `#d5d1c7` | `#3a3e45` | the border of a pill |
| `--em-example-dot-ring` | `#c9cdd3` | `#50555e` | the ring of the dot of an example the host gave no run evidence for |
| `--em-card-ground` | `#ffffff` | `#1d1f23` | the ground a card's tint is mixed over, and an outlined card's fill |
| `--em-card-text` | `#1f2933` | `#e6edf3` | the text colour a card's ink and edge are mixed toward |
| `--em-card-shadow` | `rgba(17, 24, 39, 0.08)` | `rgba(0, 0, 0, 0.35)` | a card's shadow |
| `--em-accent` | `#4f46e5` | `#8f8aff` | the selection: its lit lines and their arrowheads, a selected card's ring and slice, and the chapter bands |
| `--em-lane-wireframe` | `rgba(120, 113, 108, 0.035)` | `rgba(255, 255, 255, 0.02)` | the tint of the wireframe lane |
| `--em-lane-command` | `rgba(59, 130, 246, 0.03)` | `rgba(96, 165, 250, 0.04)` | the tint of the command and read-model lanes |
| `--em-lane-event` | `rgba(245, 159, 0, 0.045)` | `rgba(245, 165, 36, 0.045)` | the tint of the event lane |
| `--em-pill-ink` | `#61666f` | `#a3a8b0` | the text of a slice pattern pill |
| `--em-drift-ink` | `#1f2933` | `#1f2933` | the text on an amber delivery or ordering badge, whose declaration the configuration does not keep |
| `--em-edge` | `#8c919a` | `#6f757e` | an edge inside a slice, and its arrowhead |
| `--em-link-event-triggers` | `#d97706` | `#f08a24` | an EventTriggers link between slices, and its arrowhead |
| `--em-link-message-triggers` | `#7b5be4` | `#9b84ff` | a MessageTriggers link between slices, and its arrowhead |
| `--em-link-event-consumed` | `#f29d0c` | `#f5a524` | an EventConsumed link between slices, and its arrowhead |
| `--em-link-read-model-read` | `#2f9e5b` | `#3fbf74` | a ReadModelRead link between slices, and its arrowhead |
| `--em-canvas-bg` | unset (transparent) | unset | the canvas background |
| `--em-ink` | unset (inherited) | unset | the canvas's text, lines, captions and outlines (everything drawn in `currentColor`) |

Captions, chips and panels are drawn in `currentColor`, so on a dark page they take the host's
light text with no property set. Set `--em-canvas-bg` and `--em-ink` only to put the canvas on a ground
of its own.

**Overriding one palette only.** A property you set applies in both palettes. To change one, scope it
under your own theme selector:

```css
:root { --em-kind-event: #f7b24a; }
html.dark { --em-kind-event: #c47f12; }
```

How it is wired: the dark palette sets a private `--_em-*` layer on the canvas, and each colour reads
`var(--em-x, var(--_em-x, <light value>))`. That is why a host's `--em-*` always wins, and why nothing
changes where neither is set. `EVENT_MODEL_DARK_PALETTE`, `darkInkFor`, `EVENT_MODEL_THEME_TOKENS`,
`kindToken`, `kindColorVar` and `kindInkVar` are exported for a host's legend. `EVENT_MODEL_PALETTE`,
`colorFor` and `inkFor` are unchanged.

## Labels in the domain language (0.22.0, jasperfx#1362)

The code is in English and the people who own the domain read German, Spanish or French. The JasperFx
release that adds `[EventModelLabel]` puts an optional `label` on `TypeDescriptor`, `FieldDescriptor` and
the slice (computed from the type the slice is named after), and an element's `label` becomes the type's
label when it has one. **This package shows the label wherever it shows a name, and still keys and joins on
names**, so nothing a host keyed by a slice name, an element id or a type name moves.

- **Slice headers** read `sliceLabel?.(slice) || slice.label || slice.name`: a host's own `sliceLabel` still
  comes first. The header's hover gives the code name after the label, and the collapse and focus controls
  and the breadcrumb name the slice by its label too.
- **Cards** already drew `element.label`; their hover is the label, then the full code name. The width
  estimate now knows capitals and lower case in any script, so `Ä` measures like `A`. A label with spaces
  breaks between words, and a long compound word stays whole and widens its column up to the usual cap.
- **The fields panel** reads `Schadennummer: Guid`, the field and its type by their labels. A long one is cut
  short with an ellipsis rather than pushing the next fields out of the panel, so the hover gives the signature
  as shown, whole, then the code signature, as a card's hover does. A mapping names its source by labels.
  Trails, mappings and questions still join on `name`.
- **Stream rows** are captioned by the aggregate's label. **The consistency-boundary panel** shows reads,
  folds and untagged events by label, and keeps the query in code, because it is the query a developer writes.
- **The filter's search** matches a slice's label as well as its name.
- **Specification lines** show subjects, given events, streams, context read models, value keys and ignored
  members by the model's labels, when the short name the body writes belongs to one type of the model. A short
  name two types share stays as written. Tags, values, routes, refusal reasons and hotspot texts are never
  translated: hotspots are findings for the developers.
- **Enum values in specification lines** (jasperfx#1369) show by their member's label: `[EventModelLabel]` on
  an enum member reaches the wire as `memberLabels` on the enum's `TypeDescriptor`, and a value of a field
  whose type, in the model's shapes, is that enum reads `Status: Offen` instead of `Status: Open`. A flags
  combination shows each member by its label when all of them have one. A value of any other field, or one the
  enum doesn't label, stays as written.
- New exports: `typeLabel`, `isLabelled`, `sliceLabelOf`, `labelsOf` (type `ModelLabels`, the labels by the
  short names a specification writes), `fieldLabel`, `fieldTitle` and `mappingLabel`. `actText`,
  `outcomeText`, `stepsOf` and `exampleText` take an optional `labels`; `valuesText` takes an optional
  `show` for the values, as it takes `key` for the keys. `ModelLabels.value` is optional, so a host's own
  `ModelLabels` still compiles.

A model without labels, including any from a producer older than that JasperFx release, renders exactly as
before, down to the characters of the specification lines.

## An empty lane is a thin line, and a slice name keeps to its column (0.21.0, jasperfx#1333, #1334)

**A lane with nothing drawn on it collapses to a thin line** (`EMPTY_LANE_HEIGHT`, 20px) that keeps its
caption, so it can still be found but no longer takes a full band. The same goes for a stream row: the row
of an aggregate a drawn slice names but writes no event to is thin too. "Nothing drawn" is about the slices
in view, so a lane whose only cards are in hidden or collapsed slices is thin, and grows back when they are
shown. A lane with cards is unchanged. `LaidOutLane.empty` and `LaidOutLaneRow.empty` say which, the
gutter caption and band carry `data-empty`, and `layout: { collapseEmptyLanes: false }` gives every lane
its full band again (still reporting `empty`).

⚠️ Coordinates move for any model with an empty lane — a model with no wireframes is 100px shorter — so a
host that pinned positions should expect that.

**A slice's name is cut to its column with an ellipsis**, the full name on the hover, at every level of
detail. At `overview` the name is counter-scaled to 40px and used to run across its neighbours, because
the header is a column there and nothing capped the name's width. A column too narrow for even a few
letters (`MIN_VISIBLE_NAME_CHARS`, 3, plus the ellipsis, estimated by `hasRoomForName` at the size the name
is drawn) draws no name at all and keeps it on the hover and the `aria-label`; the name button carries
`data-elided`, and its pattern line goes with it.

## Rules and questions on a slice, and inferred hints (0.20.0, jasperfx#1307, #1308)

Example Mapping puts a layer between a slice and its examples: the rules. The JasperFx release that carries
jasperfx#1307 declares them on the slice (`rules`), lets a specification claim one (`specifications[].rule`,
or its body's), and computes the join on the descriptor: `exampleMap` (each rule with the identities of the
specifications claiming it, the specifications that claim none, the open questions, `isSplitCandidate`)
and `ruleHotspots` (`UnclaimedRule` for a declared rule with no specification, `UndeclaredRule` for a
claimed rule the slice does not declare). This package draws what the descriptor computed and works none
of it out itself.

**The examples strip lists the rules.** A slice with rules shows each one as a heading
(`data-testid="slice-rule"`, `data-rule`, `data-declared`) over the specifications that claim it, with the
specifications that claim no rule last under `No rule`. A specification with a body keeps its
`given` / `when` / `then` lines; one bound by identity alone is its name. The strip is the 0.19.0 strip at
the same `EXAMPLES_HEIGHT`, and the layout now makes the room for a slice that has rules even when no
specification carries a body.

**A rule the descriptor raised a hotspot about is marked where it is drawn** (`data-finding`): `no
examples` after a rule nobody has an example for, `not declared` after a rule only a specification
claims. Neither is a sticky. `hotspotsOf(slice)` includes them, so the hotspots filter keeps such a slice.

**A rule takes a colour only from the host's run evidence.** With `sliceOutcomes`, a rule's rail is green
when every specification under it passed and red when one failed (`data-verdict="done" | "inProgress"`),
and `noExamples` needs no evidence at all. Nothing is guessed: a rule with a specification that has not
run has no verdict.

**A question is the red card.** A `Prose` hotspot with `isQuestion` draws as a red card labelled
`Question` in the wireframe lane (`data-question="true"`), and the slice header counts its questions in a
red `?` (`data-testid="slice-open-questions"`), beside the muted `?` the model's own questions about fields
have had since 0.18. The origin is still `Prose`, so a host that switches on `origin` treats it as the
note it is.

**Many rules** show as a muted `split?` in the header (`data-testid="slice-split-candidate"`) when the
descriptor's `isSplitCandidate` says so. It is a signal, never a hotspot.

`ruleGroupsOf(slice)` is the pure function behind the strip: one `RuleGroup` per rule with its
specifications joined back from their identities and the hotspot about it, then the group with
`rule: null`. Beside it: `exampleMapOf`, `claimedRuleOf`, `hasRules`, `openQuestionsOf`, `ruleHotspotsOf`,
`ruleVerdictOf(rule, outcomes)`, `isSplitCandidate` and `SPLIT_CANDIDATE_RULE_COUNT`, so a host prints the
same grouping in a drawer and agrees with the canvas. A model with no rules and no questions is
coordinate-identical to 0.19, and its strip is the same DOM.

**A hint marked as a guess draws like the other hotspots** (jasperfx#1308). `Inferred()` on the slice
builder marks the hint before it (`Against`, `StartsStream`, `Pattern`, `TriggeredBy`, `Decides`) and the
descriptor carries the markers as `inferredHints`, with one `InferredHint` hotspot each on the computed
`inferredHintHotspots` and a `Hotspot` element per hotspot. So the card needs nothing from this package to
appear; 0.20.0 labels it `Inferred`, gives it a dotted outline (`data-hotspot-origin="InferredHint"`) and
counts it in `hotspotsOf(slice)`. `inferredHintsOf(slice)` returns the markers for a host's drawer. A model
with no markers is coordinate-identical to 0.19.

## A slice shows its examples (0.19.0, jasperfx#1300)

A bound specification used to be an identity and a verdict: the canvas could say a slice *had* three specs
and whether they passed, and nothing about what they stated. JasperFx 3.18 puts the example on the
descriptor as `SpecificationDescriptor.body` — Bobcat's scenario model, member for member: givens (events
with stream, tags and values; context read models; clock, tenant, actor), the one act by kind (a message
received or published, an HTTP request with its route, a query, a clock move, a foreign event, a scheduled
run), and the outcomes by kind (events with ignored members, a read model as single / partial / rows / none
with an exact or subset match, a refusal with its reason, kind and mentions, caused and scheduled messages,
a boundary expectation, nothing emitted).

**The column shows its examples under the lanes.** When any drawn, expanded slice carries a body, the
layout adds an `examplesHeight` strip (`EXAMPLES_HEIGHT`) under the last lane and every such slice fills
its part of it: one block per specification with a body (`data-testid="slice-examples"`), the scenario
name over its `given` / `when` / `then` lines with the field values inline. The strip scrolls rather than
grows, so a slice with twelve examples is as tall as one with one, and it hides at the compact and
overview levels with the rest of the card text. A pending or informational example is written muted with
its status after the name. The whole example is on the tooltip. (Since 0.24.0 an example is a pill and its
lines are in a panel below the canvas; see *An example is a pill* above.)

**The verdict badge is untouched.** A body says what the example states, never how it ran; `sliceOutcomes`
still colours the header and the `n specs` badge exactly as before, and a spec bound by identity alone
still counts there while drawing no lines.

`stepsOf(body)` is the pure function behind the lines (`examplesOf`, `hasExamples`, `scenarioOf`,
`actText`, `outcomeText`, `valuesText` and `exampleText` beside it), so a host can print the same example
in a drawer or a tooltip and agree with the canvas. A kind this package has no words for renders by its
name rather than as a failure. A model with no bodies is coordinate-identical to 0.18.

## DCB, structure and fields (0.18.0, jasperfx#1297–#1299)

The second Event Modeling wave put three things on the descriptor, and the canvas draws each on a channel
the cards were not already using.

**Consistency boundaries (jasperfx#1297).** A command slice that reads anything by tag (`reads`) sits
inside a Dynamic Consistency Boundary. Its column gets `data-dcb="true"` — a dotted rule and a pale-yellow
wash, the Query column's idiom in the aggregate's colour — and its event cards carry the tags they are
tagged with as chips along the foot (`eventTags`). Select the slice and a **Consistency boundary** panel
appears under the canvas in the dcb.events per-command shape: each read (model or projection, by which
tag, from which command member), the event types it folds, the resulting query, the projections declared
outside the boundary, and the ways the command refuses. `consistencyBoundaryFor(descriptor, slice)` is the
pure function behind it; the slice's own `boundaryQuery` is computed upstream and this only adds what the
read models fold, from `aggregates[].appliedEvents` and the producing View slice. No tag lanes: an event
belongs to several boundaries at once.

**Narrowed boundaries (jasperfx#1445).** A read narrowed by event type upstream (`.Of<…>()`, carried on the read's
`eventTypes`) shows `only RoomAdded, RoomBooked, CheckedOut` in the panel's Folds column, with `data-narrowed="true"`
on the cell. What the code reads through the boundary arrives on the read's `derivedEventTypes` (or
`derivedEventTypesUnknown`), joins `folded`, and is on each `ResolvedBoundaryRead` as `derived` and `unknown`.
`boundaryReadText(read)` renders a resolved read the way `describe-event-model` prints it:
`RoomAvailability (model) reads [RoomAdded, RoomBooked, CheckedOut] by roomNumber from RoomNumber`. Where the two
differ, the slice's computed `boundaryDisagreements` are `SourceDisagreement` hotspots on `Reads`, marked with
`boundaryReadType`; `disagreementsOf(slice)` and `hotspotsOf(slice)` include them, so they badge the slice header
like any other disagreement about a role with no card.

**Structure (jasperfx#1298).** The trigger card badges its `actor`, and the filter bar offers one chip per
actor — the grouping an actor lane gives a board, as a filter (`actorsOf`, `SliceFilter.actors`). A scheduled
automation's header shows its cadence (`scheduleLabel`: `every 5m`, `cron 0 9 * * MON`, or the schedule's
name). A `Screen` element is a new kind, white like the trigger and drawn framed, in the wireframe lane.
Descriptions ride the tooltips: an element's `description` on its card, the slice's on its header.

**Fields (jasperfx#1299).** Select a card whose type has a shape on `shapes` and a **Fields** panel lists its
fields with their flags (identity, tag, generated, pii) and mappings. Pick a field and the trail lights up:
cards in the slice whose type carries the field by name, or that the field's mapping points at, get
`data-trail="on"` and the rest fall back. A field the model says nothing supplies is marked with a magenta
`?` — it is the `IncompleteInformation` question from the model's own `incompleteInformation`, joined on
`sliceName` and `field`, and the slice header carries the count as a muted `?` badge. `fieldTrail`,
`unmatchedFields` and `questionsFor` are the pure functions.

Every member is optional and absent from any producer below the JasperFx.Events release that added it, so
an older descriptor renders exactly as it did on 0.17.

## Provenance, and disagreement between sources (0.4.0)

JasperFx.Events 2.56.0 (jasperfx#703 / #704) gave the descriptor a three-rung ladder —
`Declared < Derived < Observed` — and made a dropped claim a finding instead of a silent loss.
Four producers now feed one descriptor: Gherkin specs, the C# overlay, Wolverine's chains, and
CritterWatch's runtime observation. This package renders both halves.

**The ladder rides a second visual channel, never the fill.** Fill colour means the element KIND,
and two viewers agreeing on what a colour means is the whole reason this package exists. So
`EventModelElement.provenance` becomes a `data-provenance` attribute on the card plus a corner
marker on `Observed` only. `Declared` and `Derived` are deliberately left looking exactly as they
did: an unattributed model reads `Declared` rather than absent, so fading it would fade most of a
typical canvas — and the new information is "production has *seen* this", not "this was only
written down".

**A source disagreement is a finding, not another sticky.** `HotspotOrigin.SourceDisagreement` gets
`data-hotspot-origin` and a double outline, and its `winningClaim` / `losingClaim` go on the
tooltip. *The code says this slice emits `FundsWithdrawn`; production says `FundsWithdrawn` **and**
`AuditRecorded`* is arguably the most valuable thing a four-source model produces, and it deserves
better than the generic magenta every other hotspot gets.

⚠️ The producer projects each hotspot into an element with `ForLabel(name, Hotspot, hotspot.Text)`,
so the label **is** the hotspot text — that is the only join a viewer has back to the origin, and
`hotspotFor` relies on it.

Both fields are optional. A descriptor from a producer still on JasperFx.Events < 2.56 renders
exactly as it did on 0.3.0, with no attribute invented for a rung nobody claimed. Bobcat's own C#
still pins 2.54.0, so its generated descriptors are in that category until that pin moves.

⚠️ **Not the same axis as CritterWatch's `LifecycleProvenance`**, despite `Observed` appearing in
both. That one reconciles a single edge across static and runtime discovery, where `Confirmed`
means "both sources agree" — not "seen in production". This one is a ladder of authority.
`Declared` and `Derived` both map onto its `Inferred`, and its `Confirmed` has no rung here:
agreement is expressed by the *absence* of a `SourceDisagreement` hotspot.

## Edges are drawn, and routed here (0.6.0, bobcat#181)

`EventModelSliceDescriptor.Edges` is computed upstream from the typed roles on every read —
precisely so no renderer invents its own opinion about what connects to what — and this component
used to lay them out and then draw nothing. It draws them now, as one pointer-inert SVG layer
behind the cards.

**The route is computed in `layout.ts`, not in the component.** A polyline is as much a rendering
claim as a coordinate, so `LaidOutEdge.points` joins position in the pure layer: same descriptor,
same picture, checkable by a test. Two shapes, because the canvas has two kinds of relationship:

- **Along a lane** (command → handler → aggregate) the flow is left to right, so the edge is a
  straight line between the two facing card edges.
- **Across lanes** (command → event, event → projection) it is an orthogonal elbow turning at the
  middle of the lane gap. A diagonal would cross the band divider at an arbitrary angle and read as
  a different kind of statement; the elbow reads as "down into the next lane". A card sitting
  directly above its partner gets one straight drop instead of an elbow with two zero-length legs.

Both are direction-aware — an edge pointing back up or left leaves the *other* face of its source,
because declaration order is the producer's and nothing promises it matches flow order.

An edge whose endpoints were not both *drawn* is dropped, which is a slightly stronger test than
the "not both declared" one it replaces: an element in a lane this package does not know is
dropped from the canvas, and an arrow into empty space would read as a modelling claim rather than
as the producer bug it is.

## Reading a big model: zoom, pan, and what each slice is (0.7.0)

The 2026-08-31 review of a real 106-slice canvas produced four notes, all answered here so both
consoles inherit one answer.

**Zoom and pan (bobcat#182).** Zoom is a CSS transform on a wrapper, deliberately *not* a scale
factor threaded into `layoutEventModel`: layout is a pure function of the descriptor, and letting
the viewport change it would put the two viewers' agreement at the mercy of how wide someone's
window happens to be. The wrapper carries its own scaled `width`/`height`, because a transform does
not change layout size and the scroller would otherwise still think the canvas was its 100% self.
Stops (25%–200%) rather than a continuous ramp, so a reader can return to a zoom they had; the
level doubles as the reset. **Fit** is the one zoom that is not a step — "all of it on screen" is a
measurement, not a preference — and it never zooms *in* to fill, because a small model blown up to
200% looks like a mistake. It is clamped at 25% like every other zoom, so a genuinely enormous
model fits as far as legibility allows and no further. Drag-to-pan on the background; a drag that
starts on a button is not a pan.

**Bound-specification count (bobcat#183).** A badge on every slice header — `3 specs`, or `no spec`
spelled out, because zero is the drift case the canvas already colours orange and it should read as
a finding. Where the host passes `sliceOutcomes` the badge carries the verdict too, so a failing
slice says so at the same glance it says it has three specs.

**Trigger kind and routes (bobcat#184).** A 12px glyph per `triggerKind` in the slice header —
globe, envelope, clock, person, paired arrows, box-with-arrow — with `triggerOrigin` on its tooltip,
which is where the route lives now that wolverine#4181 stopped the HTTP source claiming
`TriggerLabel`. Inline path data rather than an icon dependency: this component ships to two
consoles with different icon sets, and a shared third is the one thing neither host wants. A trigger
card whose label *is* a route renders its verb as an outlined badge and the path beside it — the
verb is fixed vocabulary a reader recognises by shape, and outlined rather than filled because fill
means the element kind.

**A source disagreement reads as a finding (bobcat#178).** The producer makes the hotspot's text the
element label, so the card used to lead with the role name and a clipped sentence — and the reviewer
who designed the feature read it as a malformed events list and asked what it was for. That reading
was the finding. A hotspot card now renders structure: what kind of finding it is, then (for a
disagreement) the role and both claims with their rungs, kept above dropped and the dropped one
struck through. All from the typed `role`/`winningClaim`/`losingClaim`, so nothing is parsed back
out of the sentence, and a disagreement whose pair did not survive the wire degrades to its text
rather than to half a finding. Promoting findings out of the lanes into a strip above the canvas —
the other candidate on the issue — stays unbuilt: position is what says which slice a finding
belongs to, and a strip would have to repeat that in words.

## Three things the first pass left on the table (0.8.0)

Shaking the 0.7.0 canvas out against a real 106-slice model turned up three gaps, each in one of
the features it had just shipped:

- **Zoom anchored at the top-left.** `transform-origin` is `0 0`, so changing the zoom moved the
  canvas out from under the reader — on a 41,000px model, zooming in while reading slice 80 threw
  them back to slice 1. The scroll offset now moves with the scale, so "closer" means closer to
  what you were looking at. It clamps at zero rather than scrolling negative at the left edge.
- **The spec badge was a label.** It names the specifications bound to a slice, so a reader clicks
  it expecting to see them, and nothing happened. It is a button now, opening the same drawer the
  slice name opens.
- **A route-named slice spent its header width on the verb.** Wolverine names a query slice for its
  verb and route (`GET /api/clients/{id}/accounts`), so the header's scarcest resource went on a
  word the trigger glyph beside it already says. The verb is badged the way it is on a route card —
  three characters instead of eight, and the path starts where the eye expects it. The name itself
  is untouched; this is only how it is drawn.

## A chapter band's name can be read (0.17.1)

A chapter band faded its fill with `opacity: 0.1`, and opacity applies to the whole element, so the band's name was
drawn at 10% too and could barely be seen. The fill now carries the alpha (`color-mix` with `currentColor`) and the
name is drawn at full strength. A dimmed band fades its fill to 5% and its name to 45%.

## Two hooks for a host with more to say (0.17.0)

Both are optional, and a host that uses neither renders exactly what 0.16.0 did.

- **`card-badge` slot.** Rendered inside each card, in its bottom-right corner, with
  `{ element, slice, sliceName }`. CritterWatch uses it to put runtime readings and active alerts on
  the cards they belong to. The card is a `<button>`, so badge content must not be interactive: a
  click on a badge is a click on its card, and a badge is about the page its card opens. The badge
  takes the pointer, so a `title` on its content shows as its own tooltip. A card the host renders
  nothing for gets an empty, hidden badge.
- **`sliceLabel` prop**, `(slice) => string`. What a slice header says when it should differ from
  the slice's `name`. The name stays the key everywhere (collapse, outcomes, focus, links, the
  `slice-click` payload). A host drawing several applications on one canvas qualifies the names to
  keep them unique, since two services may each have a `PlaceOrder`, and uses this to make the header
  read `PlaceOrder` again under a chapter band naming the service. A labelled route still gets the
  method badge.

## A source disagreement is a badge, not a sticky (0.16.0, jasperfx#1084)

Every hotspot used to render as the same red sticky, so a source disagreement read with the same alarm
as a pending spec or a pattern violation. A disagreement is often benign (two sources naming one
handler differently), and on CritterWatch's dev fleet the canvas became a wall of red that operators
learned to ignore.

- **The disputed card wears a muted "≠"** instead. The role picks the card: `HandlerType` the handler,
  `CommandType` the command, `EmittedEvents` / `ConsumedEvents` the events (only the ones either claim
  names, so the agreed ones stay clean), and so on. Both claims, with rung and source, go on the card's
  tooltip. The card gets `data-disagreement="true"`, and the glyph is generated content, so the card's
  text is still exactly its label.
- **A role with no card** (`Origin`, `TriggerKind`, `Pattern`, `Domain`, …), or whose cards are not on
  the slice, badges the **slice header**.
- **Findings keep their stickies**: `PendingSpecification`, `PatternViolation`, `ModelCollapse`,
  `SliceCollision`, `UnresolvedSpecification`.
- **`disagreementPresentation`** prop: `'badge'` (default) or `'sticky'` for the old rendering. The
  same choice is `LayoutOptions.disagreements` for a host calling `layoutEventModel` directly; in badge
  mode the disagreement's card takes no space.
- **For a host's legend and selection detail**: `placeDisagreements(slice)` returns which card ids
  (and which header) each disagreement marks, `disagreementLines(hotspots)` renders both claims, and
  `disagreementsOf` / `isDisagreementElement` / `disagreementElementIds` find them. Key a legend's
  "sources disagree" entry from these, not from `slice.hotspots`, so it describes what the canvas draws.
- `EventModelClaim` gains `source`, the contributing source when it named itself (jasperfx#859).

## Who and how, handler identity, typed origins (0.15.0, jasperfx#1007)

- **`triggeredBy`.** `Human` answers *who* triggers a slice; the other trigger kinds answer *how* the
  code receives it. When a declared `Human` meets a derived `Http`, `Grpc` or `MessageHandler`,
  JasperFx keeps the derived kind on `triggerKind` and the `Human` on `triggeredBy` instead of raising
  a source disagreement. The trigger glyph's tooltip adds *by Human action*.
- **`handlerType` / `handlerMethod`** on the slice: the user's handler or endpoint class and method,
  never Wolverine's generated handler, so a host can navigate to the code.
- **`PublisherOrigin`** is exported, with `httpRouteName`, and `triggerOrigin` is typed as the object
  the wire actually carries (a string is still accepted). The tooltip reads the origin's label rather
  than printing `[object Object]`.
- **`readsFrom`** is declared on the slice type.
- `EventModelRole` gains `TriggeredBy`.

## Query slices (0.14.0, jasperfx#1003)

JasperFx.Events added a fifth slice pattern, `Query`: a read with no state change — trigger → read of
a read model, aggregate or document → response. Classic Event Modeling folds the read into the View
slice; the Critter Stack draws the endpoint that reads as its own slice, so its trigger, specs and
drilldown have somewhere to live.

- **Every slice column carries `data-pattern`.** A `Query` column gets a dotted read-model-green rule
  and a faint green wash, and spells its pattern out at every level of detail. Card fills are
  untouched: fill colour still means the element kind.
- **The read is the existing `ReadModelRead` link** (dashed), from the View slice's read model to the
  query's. Nothing new to route; the producer computes the link from the query's `readsFrom`.
- **A query that writes is a finding.** JasperFx.Events computes `patternViolations` on the slice — a
  `PatternViolation` hotspot per offending role — and draws each as a Hotspot card. The card joins it
  the same way it joins a stored hotspot, labels it *Pattern violation*, and gives it a dashed outline.
- **`SliceFilter.patterns`** narrows the canvas by pattern (`new Set(['Query'])` is every read
  endpoint), `patternsOf()` lists a model's patterns in first-appearance order, and `hotspotsOnly`
  counts pattern violations.

The mirror also gains `PatternViolation` on `HotspotOrigin` and `ViewProjection` on `EventModelRole`,
which had been missing, and — for jasperfx#1004 — `identityType` and `provenance` on
`AggregateDescriptor` plus the model-level `AggregateIdentity` role a disagreement about it names.

## Chapters: the band above the slices (0.12.0, bobcat#298)

Every Event Modeling tool surveyed uses **chapters** as the answer to "zoom into a part":
eventmodelers.ai draws "a wide blue arrow spanning several slices … useful once a model grows past
a single screen's width and needs a table of contents"; Miro uses frames; emlang documents are per
chapter. The descriptor now carries `chapter` on a slice (jasperfx#824) — Bobcat's emlang import
keeps the board's chapter, a curated file declares `chapter:`, a `.feature` tags `@chapter:` — and
the canvas draws it.

**Bands.** `layoutEventModel` emits `graph.chapters`: one `LaidOutChapterBand` per **contiguous
run** of drawn slices sharing a chapter, spanning exactly their columns, in a strip
`CHAPTER_BAND_HEIGHT` (28px) tall above the first lane. The strip exists only when a drawn slice
has a chapter — `graph.chapterBandHeight` is 0 otherwise and an unchaptered model is
coordinate-identical to 0.11.0. A band is the wide arrow: `currentColor` at low alpha, clipped to an
arrowhead on the right, the chapter's name once, and at `overview` the name grows to 24px because
the bands are what a reader navigates a 106-slice model by when the cards are colour blocks.

**The canvas never reorders.** Declaration order is the producer's statement about sequence, so a
chapter whose slices are interleaved with another's draws one band per run, each with the same
name, rather than being pulled together. Slices with no chapter sit under no band. Hidden slices
are not drawn and so are in no band: filter a chapter's middle slice away and its neighbours become
one run. Nothing orders chapters relative to each other — upstream carries the name and nothing
else — so the order on the canvas is the order the producer declared its slices in.

**Focus hierarchy.** A band is a button: click it and the whole chapter — every run of it — fits the
viewport and the rest dims, the same way a slice's ⌖ does. The ladder is now model → **chapter** →
slice → bound spec. The breadcrumb's middle rung is the slice's chapter when it has one and its
domain otherwise, never both: the two are orthogonal (a bounded context has many chapters), and a
trail showing both would be two axes pretending to be one hierarchy. `focus=chapter:<name>` is a
legal URL focus, `slicesInChapter` is exported beside `slicesInDomain`, and `FocusTarget.kind`
gains `'chapter'`.

**Filter.** The filter bar gains one chip per chapter, in the model's order rather than
alphabetical (a chapter is a sequence, not a set), beside the domain chips. `SliceFilter.chapters`
narrows like `domains`, and a chapterless slice is excluded by a chapter filter for the same
reason an undomained one is by a domain filter. `chaptersOf(descriptor)` lists them.

## Cause and effect, drawn (0.11.0, bobcat#295)

`EventModelDescriptor.links` has been computed upstream since JasperFx.Events 2.69 — one entry per
cross-slice cause→effect relationship, joined from the roles every slice already stamps. The canvas
laid them out and drew nothing. Now it draws them, and the *how* is most of the design.

**Corridor routing.** The grid leaves an empty horizontal band between card rows. A link drops out
of its source into the band, runs along a **track** inside it, and rises or drops into its target —
so it never crosses a card on the way. Tracks are allocated per band, **first-fit over x-intervals,
left to right**: two runs that overlap get different tracks and cannot overprint, two that cannot
collide share one, so a wide model does not accumulate a track per link.

**Bundled by source.** Every link leaving one element shares one trunk and one track. Four
consumers of an event are four branches off one line, not four lines — the trunk *is* the stream
leaving the fact, which is how a reader already thinks about it, and it is the single biggest
clutter reduction in the feature.

⚠️ **The honest limit.** A link between lanes that are not adjacent runs its corridor in the band
beside the *source*, so its far vertical leg passes the rows in between at the target's x. The
corridor never crosses a card; that one leg may. Routing through every intervening band is a much
bigger router for a case that is rare on a real board.

**The chevron is the other half, and at 106 slices it is the important one.** Event Modeling's own
convention is to repeat a sticky where it is consumed rather than draw a connector back — and the
descriptor already repeats. So an element that is the far end of a link carries `◂ OpenAccount` in
its corner, naming where its input came from. Clicking it selects that origin and scrolls to it. A
slice name stays readable at a zoom where a 3,000px arrow does not.

**Faint at rest, lit by selection.** Links draw thinner and fainter than intra-slice edges — an
edge is a statement about one slice's internals, these cross the whole board, and at fleet size
they would otherwise become the picture. Selecting a card or slice lights its links; the toolbar's
**⇢ all / selected / none** cycles how much of the layer is drawn at all, and `none` is the canvas
exactly as it was before this shipped.

**One glyph per kind, no labels:** `EventTriggers` and `MessageTriggers` solid, `EventConsumed`
dotted, `ReadModelRead` dashed. The far end's own label already says what travelled.

Since 0.24.0 links are coloured by kind and dashed, and the selection's lines are lit in the accent colour
while the rest fade; see *Cards and lines* above.

`layoutEventModel` gains a fourth output beside `edges`: `links: LaidOutLink[]`, each with its
`points`, its `track` and the `trackY` it runs along — pure and synchronous like everything else
here, and pinned to exact coordinates in `layout.spec.ts`, because where a link runs is as much a
rendering claim as where a card sits.

⚠️ **Not in this release:** hover-driven highlighting (selection-driven is in) and the off-screen
`⇢ N` partner badge. Both are about a reader's pointer and viewport rather than about the
descriptor, and both are additive.

## A stream is a row (0.10.0, bobcat#299)

Two slices that write `Account` put their events on the same horizontal line inside the Event
Stream lane, and that they are on one stream is then visible **with no arrow at all**. That is
decision 2 of the canvas design and the reason this is a layout change rather than a new link kind:
a shared aggregate is not a cause→effect relationship, and fanning every event of an aggregate out
to every slice that touches it draws noise where the canvas should be making a statement.

The lane becomes one row per aggregate, in the model's `aggregates` order (first appearance),
captioned in the gutter under the lane's own caption. `layoutEventModel` does it; `streamRowPlan`
is the same decision exported on its own, because *which slices share a stream* is a question about
the model rather than about the picture, and a host drawing its own legend should ask the function
the layout asks.

**Three rules, and the first is why no canvas you have already drawn moved.**

1. **Fewer than two aggregates in view ⇒ one flat row.** A row is a comparison; with one stream
   there is nothing to compare and the split would only cost height. Rows are computed over the
   slices actually *drawn*, not over the descriptor, so filtering a 106-slice model down to one
   aggregate collapses the lane back rather than leaving a stack of empty rows behind.
2. **An event sits on the aggregate whose `appliedEvents` names it**, and when a slice names
   several aggregates but no applied-event list answers, on the slice's first aggregate. The
   fallback is not a formality: a producer that cannot resolve an apply set statically emits an
   empty list, so no layout decision may *require* one.
3. **A published message is on no stream, and neither is an event whose slice writes no
   aggregate.** They share the trailing unlabelled row. The design left the messages row
   "above/below the stream rows"; one row that means *in this lane, on no stream* says more than
   two rows both captioned by their absence, and it is one row of height rather than two.

**What it costs.** 0.04ms: a 106-slice model across four streams lays out in 0.60ms against 0.56ms
flat, both sub-millisecond, both one synchronous pass, measured over 50 runs. Set
`LayoutOptions.streamRows: false` to keep the flat lane exactly as it was.

**Rendering.** `LaidOutLane` gains `rows` — always at least one, so a viewer never branches on
whether a lane was split — each with its absolute `y`, its `height`, the aggregate's type identity
as `key`, and the gutter caption as `label` (`null` on the unlabelled row, which says what it is on
hover instead). Alternate rows carry a 3.5% tint, which is deliberately the thing that still
separates them at `overview`: the captions are hidden there, and they cannot be counter-scaled the
way a column name is — the gutter is 132px wide, 33px at the 25% floor, and a caption drawn big
enough to read there would spill across the plot.

⚠️ **This release corrects a wire mirror that was wrong, not merely incomplete.** `aggregates` was
typed here as `EventModelElement[]` — which is what a slice's Aggregate *cards* are, not what the
model document carries. The real shape is `AggregateDescriptor` (`type`, `kind`, `appliedEvents`),
and `EventModelSliceDescriptor` grows the `aggregateTypes` it always had on the wire. Nothing in
this package had ever read either member, so the error was invisible until a row needed
`appliedEvents` to decide where an event goes. A consumer that read `descriptor.aggregates` as
elements was reading a member no producer fills that way.

A descriptor from a producer below JasperFx.Events 2.60 carries no `aggregateTypes`; the plan falls
back to the slice's `Aggregate` cards, which is the same claim projected into the rendering
contract.

## Navigating a big model: focus, level of detail, minimap, place (0.9.0, bobcat#296)

0.7.0 gave the canvas nine zoom stops and 0.8.0 gave it a filter bar, and a 106-slice model is
*still* ~10,000px wide at the 25% floor. What was missing was never magnification. It was being
able to say **look at this part**, see less when far out, know where you are, and send someone the
view. All four ride the same `transform: scale()` wrapper #182 built, and none of them reaches into
`layoutEventModel` — the decisions live in `focus.ts` as pure functions over the laid-out graph.

**Focus.** Pick a slice (the ⌖ in its header, or select a card and press **Focus**) and the canvas
fits that slice's **neighbourhood** — the slice plus every slice one `link` away — and dims the
rest. The breadcrumb reads `Fleet › Reporting › Slice079`; each crumb is a step out, and Esc does
the whole journey at once, back to the zoom and scroll the reader had before they focused.

⚠️ **The neighbourhood degrades to the slice alone when the descriptor carries no `links`**, which
is every descriptor a producer below JasperFx.Events 2.69 can emit — including the version this
repo pins today. Nothing here derives a link client-side: two viewers inventing their own joins is
exactly what the upstream computation (jasperfx#823) exists to prevent. Drawing the links is #295.

Two ways in rather than one, and the second is not a convenience: the slice name opens the host's
drill-down, and in the Bobcat console that is a **modal drawer whose overlay then covers the
toolbar** — "select, then press Focus" is unreachable the moment the host reacts to the selection.
Found by driving the real 106-slice canvas, not by reading the code.

**Level of detail.** A `data-lod` attribute on the viewport, set from the scale, that CSS switches
on. No re-layout, no `v-if`, and identical in both consoles by construction — a canvas of 700 cards
must not re-render because someone nudged the wheel, and two hosts must not each decide for
themselves what "less" means.

| level | scale | what it draws |
|-------|-------|---------------|
| `detail` | ≥ 0.7 | today's rendering, defined by having no rules at all |
| `compact` | 0.4–0.7 | kind colour, one-line label, spec badge; glyphs, verb badges and hotspot text drop |
| `overview` | < 0.4 | cards are colour blocks with no text; each column paints its own name and pattern, counter-scaled to survive the transform; lane captions stay |

The overview label sits *over* the top of its column rather than above it: there is only
`CANVAS_PADDING` of room above the plot — three pixels at the 25% floor — and a label hoisted into
it is simply clipped, which is what the first cut of this did.

**Minimap.** The same `EventModelGraph` again as bare `<rect>`s, below the canvas and right-aligned.
Rects only — no text, no edges — so it costs nothing to repaint on every scroll frame, and it
tracks the filter bar for free because it is handed the graph the canvas drew rather than the
descriptor.

Two things it does that the issue did not ask for, both because the real model demanded them:

- **x and y scale independently.** A uniform "~1/40" is right for ordinary proportions and wrong for
  this canvas: 106 slices is ~53,000 × 550px, near 100:1, and scaled faithfully into a corner it
  measured **222 × 3.6px** — not a map of anything. x keeps the 1/40 ceiling; y fills its box. The
  cost is card *shape*; what survives is how far along the model you are and which lanes carry
  anything, which is all a minimap is ever asked.
- **It is not drawn at all below ~2,500px of canvas** (about six slices). A canvas that fits on two
  screens has nothing for a map to answer, and a map of a two-slice model is a 30px smudge.

It is also **in flow rather than floated over a corner**: the viewport has no height of its own —
it grows to whatever the scaled canvas needs — so at the 25% floor a 106-slice model is ~140px tall
and a 72px overlay covers half the plot.

**Place.** Continuous, cursor-anchored wheel zoom (the nine stops stay as the button ladder, which
is what they were good at; a pinch is an analogue gesture and snapping it feels broken). The
component emits `viewport-change` with `{ zoom, x, y, focus, selection }` and accepts an
`initialViewport` back; `viewportToQuery` / `viewportFromQuery` are exported so a Bobcat link and a
CritterWatch link to "CreditWallet, focused" mean the same thing. **Where** that state is kept is
the host's call — the Bobcat console mirrors it into the route query with `replace`, so a URL to a
part of a 106-slice model can be pasted into a PR and Back does not walk every notch of a zoom.

A restored *focus* is re-fitted rather than restored from its offsets: a link opened on a narrower
window should still frame the neighbourhood, not land on coordinates measured somewhere else.

One non-obvious rule in the fit. `scale = clamp(min(vw/w, vh/h))` is the issue's formula, but the
scroller's height is *about the canvas height* — it grows to its content — so `vh/h` reduces to the
zoom the reader already had, and on the real model focus "fitted" 46% to 48%. `fitToRect` therefore
takes `viewport.height <= 0` to mean "the height is not constraining" and fits on width alone, and
the component decides which case it is by asking whether the scroller actually scrolls vertically.

## Card sizing: wrap, widen, then clamp (0.5.0, bobcat#180)

Cards were absolutely sized at 180px with `overflow: hidden`, so a long command name — and worse,
an HTTP trigger label like `POST /accounts/{id}/deposit` — was simply cut off mid-glyph. The
strategy is decided here once so both consoles inherit it, in this order:

1. **Wrap at the points a reader would break the name themselves.** CSS gives a browser break
   opportunities at spaces and hyphens and nowhere else, and `DepositMoneyIntoAccount` has neither
   — it is one unbreakable word. `segmentLabel` splits at camel humps and after `/ \ . _ - : , +`,
   and the card renders the segments with `<wbr>` between them.
2. **Widen the column only when wrapping is not enough.** `cardWidth` (180) became the *floor*, and
   a column grows to fit its own widest label in `LABEL_TARGET_LINES` (2) lines. Per column, not
   per card: cards in a column line up under each other, and ragged widths inside one lane read as
   a broken grid rather than as "this name is longer".
3. **Clamp past the cap.** `maxCardWidth` (320) stops one pathological route owning the canvas;
   beyond it the label clamps to `MAX_LABEL_LINES` (3) with an ellipsis. The full text was already
   on the card's tooltip, which is what makes truncation acceptable rather than lossy.

Set `maxCardWidth` equal to `cardWidth` to get the old fixed grid back.

**Widths are estimated, never measured** — `estimateTextWidth` is a small per-character model, not
`canvas.measureText` and not a DOM pass, because layout must stay a pure function of the descriptor
(below). The estimate only ever chooses a column width, and steps 1 and 3 absorb whatever it gets
wrong: an estimate 10% out costs a slightly roomy or slightly tight column, never a clipped name.
That is also why the type scale (`LABEL_FONT_SIZE`, `LABEL_LINE_HEIGHT`, `CARD_PADDING_X`) lives in
`layout.ts` and is written onto the card as inline style — a width computed from one font size and
rendered at another is a clipped label with no traceable symptom.

**Considered and rejected:** shrink-to-fit type scale (a canvas of six different text sizes reads
as noise, and the small end is unreadable at the zoom levels these are viewed at), and
truncate-with-title alone (it hides exactly the distinction — `OrderPlaced` vs `OrderPlacedV2` —
that the reader came to the canvas to see).

## Layout is pure, and that is the point

`layoutEventModel(descriptor, options)` is synchronous and free of any graph library — no elk, no
worker, no measurement pass. The acceptance criterion for this package is that the same descriptor
renders identically in both viewers, and "identically" is only checkable if position is a function
of the descriptor alone. `layout.spec.ts` therefore asserts exact coordinates.

Slices are vertical columns in declaration order; lanes are horizontal bands in the canonical
top-to-bottom order (`Wireframe`, `Command`, `EventStream`, `ReadModel`); an element sits where its
slice column meets its lane band, and several elements in one cell run left to right.

Three behaviours worth knowing, each pinned by a test:

- **Declaration order is preserved, never sorted.** It is the producer's statement about sequence.
- **A dangling edge is dropped.** Drawing a line to nowhere would read as a modelling claim rather
  than the producer bug it is.
- **An unknown lane is dropped, not stacked at y=0**, where it would overlap the wireframe lane and
  look like a rendering bug rather than "this descriptor came from a newer JasperFx".

## Development

```bash
npm install
npm test          # vitest run
npm run typecheck # vue-tsc -b
npm run build     # vite lib build + rolled-up .d.ts
```

CI gate: `.github/workflows/event-model-frontend.yml`.
