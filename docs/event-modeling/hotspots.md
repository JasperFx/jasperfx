# Hotspots

A **hotspot** is the model admitting it does not know something yet. On a whiteboard it is the pink sticky note with a question mark on it; on a JasperFx Event Model it is a `HotspotDescriptor`, rendered in the wireframe lane in the canonical hotspot magenta (`#E91E63`).

Two of them you write, and the difference between those two matters more than it looks. The other two you never write: the merge and the collapse emit them when they lose something.

## A pending specification is a hotspot

This is the primary mechanism, and the one you should reach for first.

When a slice has a specification bound to it that cannot pass yet — no bound steps, or steps that fail — the binding source stamps a hotspot on that slice automatically. Nobody writes it, and nobody has to remember to delete it: the day the spec passes, the hotspot is gone.

In IncidentService, the sample has no `ResolveIncident` slice yet. Rather than write a note about it:

<!-- snippet: sample_incident_service_pending_spec_hotspot -->
<a id='snippet-sample_incident_service_pending_spec_hotspot'></a>
```cs
public class ResolutionSlices : EventModelDefinition
{
    public override string Name => "Helpdesk";

    public override void Configure(EventModelBuilder builder)
    {
        builder.Slice("ResolveIncident")
            // The question is sharp enough to name a scenario, so name it. The spec is
            // pending, and a pending spec is a hotspot — one that retires itself the day
            // the spec passes, which a prose note never does.
            .TriggeredBy("Agent clicks Resolve")
            .LinksToSpecification("Resolve Incident/An agent resolves a pending incident");
    }
}
```
<sup><a href='https://github.com/JasperFx/jasperfx/blob/master/src/DocSamples/EventModeling/IncidentServiceEventModel.cs#L62-L79' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_incident_service_pending_spec_hotspot' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The scenario named there does not exist yet either. That is the point — the model shows an unbuilt slice with an open question on it, and the question closes itself when someone writes the code that makes the scenario pass.

## Prose hotspots

Sometimes there is nothing to write a specification *against* yet. The question is real, but it is not yet sharp enough to name a scenario — you do not know the rule, so you cannot write the test.

`Hotspot("…")` puts that question on the canvas:

<!-- snippet: sample_incident_service_hotspots -->
<a id='snippet-sample_incident_service_hotspots'></a>
```cs
public class IncidentServiceHotspots : EventModelDefinition
{
    public override string Name => "Helpdesk";

    public override void Configure(EventModelBuilder builder)
    {
        // Not about any one slice — nobody has decided this yet
        builder.Hotspot("Do we own the SLA clock, or does the CRM?");

        builder.Slice("CloseIncident")
            // Both of these rules are sitting commented out in CloseIncidentEndpoint.
            // Written down here, they show up on the canvas instead of in a code comment
            // nobody outside the team will ever read.
            .Hotspot("Can an incident be closed before the customer acknowledges the resolution?")
            .Hotspot("What happens to an outstanding response to the customer when we close?");

        builder.Slice("ArchiveIncident")
            .Hotspot("Three days is a guess. Ask legal what retention actually requires.");
    }
}
```
<sup><a href='https://github.com/JasperFx/jasperfx/blob/master/src/DocSamples/EventModeling/IncidentServiceEventModel.cs#L37-L60' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_incident_service_hotspots' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Those first two are not invented. Open `CloseIncidentEndpoint` in the Wolverine sample and you will find both rules sitting in a commented-out block:

```csharp
/* More logic for later
if (current.Status is not IncidentStatus.ResolutionAcknowledgedByCustomer)
    throw new InvalidOperationException("Only incident with acknowledged resolution can be closed");

if (current.HasOutstandingResponseToCustomer)
    throw new InvalidOperationException("Cannot close incident that has outstanding responses to customer");
*/
```

That is a hotspot in its natural habitat: a real, undecided rule, parked in a comment where only somebody already reading that file will ever see it. Declared in the overlay, the same two questions appear on the canvas in front of whoever is looking at the model — including the people who would actually know the answer.

## Slice-level or model-level

`Hotspot` exists on both builders and they mean different things:

| Call | Attaches to | Use when |
|------|-------------|----------|
| `builder.Slice("X").Hotspot("…")` | That slice | The question is about one thing the system does |
| `builder.Hotspot("…")` | The whole model | The question spans the flow, or is not about any one slice |

A slice hotspot renders as an element in that slice's wireframe lane. A model hotspot lands on `EventModelDescriptor.Hotspots` and is rendered by the viewer wherever it shows model-level notes.

A slice that is *nothing but* a hotspot still renders one element — which is exactly what you want for a slice you have thought about but not built.

## A source disagreement is a hotspot

The third origin is one of the two you never write. When two sources describe the same slice and make **different** claims about the same role, the merge keeps one and records the other as a `SourceDisagreement` hotspot:

> ⚠ `EmittedEvents: Observed claims OrderPlaced, AuditRecorded; Derived claims OrderPlaced`

*The code says this slice emits `OrderPlaced`; production says it appends `OrderPlaced` **and** `AuditRecorded`.* That is arguably the most valuable thing a four-source model can tell you, and a first-wins merge destroyed exactly that signal — the losing claim vanished with no trace.

Alongside `Text`, a disagreement carries the structured form for a reader that wants to act on it:

```cs
hotspot.Role;          // EventModelRole.EmittedEvents
hotspot.WinningClaim;  // (Observed, "OrderPlaced, AuditRecorded") — what the merge kept
hotspot.LosingClaim;   // (Derived,  "OrderPlaced")                — what it dropped
```

A pair rather than a list because merges are pairwise: three sources disagreeing about one role leave two findings, each naming the two claims that actually met.

### A rung is not an identity

`Provenance` says which rung a claim came from, and a rung can hold **several sources**. Spec-first work has a declared model file *and* specs, and both are `Declared` by construction; add production observation and several sources can share `Observed` too. So a finding rendered from the rung alone says almost nothing:

> ⚠ `Pattern: Declared claims Automation; Declared claims Command`

That reads as one source contradicting itself, and there is no way to find either party. A source fixes it by naming itself — stamp `Origin` on the slices it contributes, with whatever identity it can supply: a file path, a suite or assembly name, a store URI. The finding then names them:

> ⚠ `Pattern: file://CritterCrush.emodel.yaml claims Automation; suite://CritterCrush.Specs claims Command`

and each claim carries the identity beside the rung, which is still how you decide which one to trust:

```cs
hotspot.WinningClaim.Provenance;  // EventModelProvenance.Declared — the rung
hotspot.WinningClaim.Source;      // "file://CritterCrush.emodel.yaml" — who, or null
hotspot.WinningClaim.Claimant;    // the source when it named itself, else the rung
```

A source that did not attribute itself still renders as its rung, so nothing that worked before changes. Two *anonymous* sources on one rung say so — `two Declared sources disagree — kept Automation, dropped Command` — rather than naming the rung twice, and one source genuinely contradicting itself is the one case that reads that way.

**Nothing is recorded when nothing is lost.** Two sources on the same rung whose lists union have not disagreed about anything; neither have two sources making the *same* claim from different rungs — the code saying `OrderPlaced` and production agreeing is the happy case, and it is silent. A role only one source claims is not a disagreement either, because the other never spoke. What does get recorded is any claim the merge actually dropped, including the one first-wins has always discarded when two same-rung sources name different handlers.

### Where a slice came from: the `Origin` role

`Origin` merges like any other role, so two sources that contributed the same slice from two different stores leave a disagreement naming both stores. But an origin is not always a claim about where the slice *lives*. Sometimes it only says who reported it, and then a difference is not a disagreement:

- a **declared** origin names the model file or definition that wrote the slice down;
- an **observed** origin names the service the slice was watched on (CritterWatch stamps `critterwatch://observed/{service}`).

So when one side's origin is `Declared`, or exactly one side's is `Observed`, the higher rung keeps its origin and nothing is recorded. Runtime observation meeting the code confirms the slice. It doesn't contradict it. Two derived stores, or two observed services, still disagree.

### An endpoint and a message handler aren't a disagreement

A command reachable both over HTTP and as a message folds into one slice from two `Derived` sources, by design. Nothing is wrong with either source and there's nothing to fix, so that fold raises no hotspot on `TriggerKind`, `HandlerType` or `Origin`. The slice keeps the HTTP side and carries the message handler on `AdditionalEntryPoints`; see [Two entry points to one command](/event-modeling/descriptors#two-entry-points-to-one-command).

### Two labels for one type

An [Event Model label](/event-modeling/declaring#labels-in-the-domain-language) belongs to a type wherever the type appears, so the model keeps one. Two different labels for a type of the code mean that one source was built from older code: every source reads the label from the same attribute, so the rung says nothing about which label is current. The first label the merge collects wins, newest first when the caller knows which source is newest ([Labels](/event-modeling/descriptors#labels)). The other is recorded once, with no `Role`, on every slice that holds the type:

> ⚠ `Label of ClaimReported: Derived claims "Schadenmeldung"; Declared claims "Schaden gemeldet"`

The first claim is the label the model kept: here a newer build of the code gave the event a new label, and the specifications pushed before that still carry the old one. The badge goes away when the older source catches up. A type that only the shapes hold keeps its disagreement on the model.

A label declared by name, with no type behind it, settles by rung like any other claim, and so does a field's label. A field's disagreement stays on the model, with `Role = Fields`: `Label of ClaimReported.ClaimId: …`.

A source that sends no label for a type another source labelled hasn't disagreed with it: the label goes on every card of the type.

### A delivery the configuration breaks is a hotspot <Badge type="tip" text="3.29" />

A message type's [declared delivery guarantee and ordering](/event-modeling/declaring#delivery-and-ordering-of-messages)
are compared with what the configuration delivers as built, inferred from what a code-derived source observes of the
endpoints the type goes through, the weakest end deciding. A guarantee is a floor, so a configuration that delivers
more than was declared keeps it, except `AtMostOnce`, which any redelivery breaks. A declared guarantee the inference doesn't keep is a
`SourceDisagreement` marked `MessageDisagreement = Delivery`, and a declared ordering it doesn't keep is one marked
`MessageDisagreement = Ordering`. Both name the declared value, the inferred value and the endpoint, carry the message's
name on `MessageType`, have no `Role`, and sit on the model, since the declaration belongs to the message type rather
than to one slice:

> ⚠ `Delivery of CartPublished: declared AtLeastOnce, but the configuration delivers FireAndForget: the sender on rabbitmq://queue/carts is buffered`
>
> ⚠ `Ordering of CartPublished: declared sequential, but the configuration is unordered: observed listener local://carts: Buffered, no inbox, unordered`

The inferred value is the winning claim, because it's what runs, and the declaration the losing one, as in every
disagreement between the code and the model. Winning doesn't make it right: the fix is either to change the
configuration or to change a declaration that asked for more than the design needs, and only the team can say which.
What each guarantee and ordering means, why a stronger configuration keeps a weaker declaration, and why `AtMostOnce`
is the exception, is in [Declared and inferred](/event-modeling/declaring#declared-and-inferred). `HotspotDescriptor.DeliveryDisagreement(…)` and `OrderingDisagreement(…)`
build them, so a source can raise one itself; `MessageDeliveryDescriptor.Disagreements()` is the comparison. Two
declarations of one message that differ are the same kinds of disagreement, with the higher rung's declaration kept.

The kind is a marker rather than a new origin or role, like `IsQuestion`: a reader older than 3.29 skips the member it
doesn't know and draws the disagreement it always drew. A message nobody declared has no disagreement, however it's
configured. For one that crosses a commit boundary, the deriving source can ask the standard question,
`HotspotDescriptor.UndeclaredDelivery("CartPublished")`, a [question](#a-question-is-the-red-card) with
`MessageType` set. Why that case gets a question is in
[A message nobody declared](/event-modeling/declaring#a-message-nobody-declared).

### A boundary the code does not read is a hotspot <Badge type="tip" text="3.30" />

A read [narrowed by event type](/event-modeling/declaring#narrowing-a-boundary-by-event-type) with `.Of<…>()` is compared with the event types a derived source says the code reads through the same boundary. Wolverine (7.2 and later) names the events the handler's `[DcbModel]`/`[BoundaryModel]` aggregate folds, the parameter types of its `Apply`, `Create` and `Evolve` methods, on `BoundaryReadDescriptor.DerivedEventTypes`. When the two sets differ, the slice has a `SourceDisagreement` on `Reads`, marked with the model's name on `BoundaryReadType`:

> ⚠ `Boundary of RoomAvailability by roomNumber: the code reads CheckedIn, which the declaration does not name; the declaration names CheckedOut, which the code does not read. Correct the .Of<…>() or the events the code folds`

The rules:

- **Per model.** Each model or projection the slice reads by tag is compared once, over all of its reads, because what the code folds is a fact about the model rather than one tag. Declaring `Of<…>()` after each of two tags compares their union.
- **Either direction.** The code reading an event the declaration doesn't name is a disagreement, and so is the declaration naming one the code doesn't read. Names match by short name, so a [declared stub](/event-modeling/declaring#types-or-names) `Of("CheckedOut")` matches the real `CheckedOut`.
- **Silence is not disagreement.** Nothing is raised when one of the model's reads declares no event types, when no derived source named any, or when the derived source marked them unknown (`DerivedEventTypesUnknown`). Wolverine marks an aggregate that folds through `Evolve(object)` or over the whole batch unknown, since it can't say which events that is.

The derived claim is the winning one and the declaration the losing one, as in every disagreement between the code and the model, and both are on the merged read: the merge keeps the declared `EventTypes` beside the derived `DerivedEventTypes` rather than dropping either. So the hotspot is computed on every read, on `EventModelSliceDescriptor.BoundaryDisagreements`, not stored in `Hotspots`. It goes away as soon as the declaration or the code is corrected, and each one is also drawn as a `Hotspot` element. `HotspotDescriptor.BoundaryDisagreement(readType, derived, declared, text?)` builds one, so a source can raise it itself.

### A lifecycle or a read key the code says differently is a hotspot <Badge type="tip" text="3.37" />

A view [declared](/event-modeling/declaring#keyed-reads-and-view-lifecycles) `Inline()` whose projection the store registers `Async` has a `SourceDisagreement` on `ViewLifecycle`. A keyed read declared `Reads<Inventories, AddItem>(x => x.ProductId)` that a derived source keys by `CartId` has one on `ReadKeys`, valued `Inventories by ProductId` against `Inventories by CartId`, one per read model the two sides key differently.

Unlike other disagreements, the declared claim is the winning one here. The declared lifecycle and key are what code generation advises from, so the merge keeps them, and the code's value is the losing claim. A lifecycle or key only one side states is not a disagreement, and neither is the same value on both sides.

Both roles were added in JasperFx 3.37. A reader on 3.27 or older, such as a CritterWatch 2.0.0 to 2.0.2 console, can't read a model that names them: upgrade CritterWatch to 2.1.0 or later.

### How the canvas draws a disagreement

`@jasperfx/event-model-vue` (0.16.0 and later) draws a source disagreement as a small muted **≠** on the card that renders the disputed role, not as a red sticky of its own. A disagreement is often benign, for example two sources naming one handler differently, and a canvas of red stickies teaches operators to ignore all of them. The handler card carries a `HandlerType` disagreement, the event cards an `EmittedEvents` one, and a role with no card (`Origin`, `TriggerKind`, `Pattern`, …) badges the slice header, as does a label disagreement, which has no role. In the behaviour view (0.24.0, the toolbar's **Hide implementation**), the canvas draws no handler, aggregate, message or projection cards, so a disagreement about one of them badges the slice header too. Both claims go on the tooltip. The other hotspot kinds are findings and keep their stickies. A host that wants the old rendering passes `disagreement-presentation="sticky"`.

## A collapsed model set is a hotspot

The fourth origin is the other one you never write. One service can host several Event Models — a modular monolith where each module names its own through `StoreOptions.EventModelName` is exactly that — and a consumer whose wire carries only a single `EventModelDescriptor` has to fold them. `EventModelSetDescriptor.Collapse()` does the fold at the caller's choice and records it:

> ⚠ `Billing hosts several Event Models and they were collapsed into one: HelpDesk, Incidents`

Like a disagreement, it carries the structured form alongside the prose:

```cs
hotspot.ServiceName;          // "Billing"
hotspot.CollapsedModelNames;  // ["HelpDesk", "Incidents"] — in the order they were folded
```

That is the half a consumer acts on. A console that wants to offer a model picker exactly when the server says it collapsed can show one and populate it from the same answer, rather than asking a second question or pulling identifiers back out of a formatted sentence.

Collapsing *one* model loses nothing, so it records nothing — a service that really does host a single model produces what it always did.

::: tip Hotspots are never arbitrated
Every other role goes to the highest rung that claims it. `Hotspots` always unions, because hotspots are annotations rather than claims about the system — letting a higher-rung source's list replace a lower one would throw away the findings this exists to record.
:::

## A slice-name collision is a hotspot

The fifth origin is another one you never write. Slices merge by name, so if **one** source hands over two *different* slices under the same name -- two different handler types -- folding them together would attribute one handler's output to the other. That's exactly what used to happen when two modules in a modular monolith handled the same message.

The merge refuses to do that now. It keeps the first slice, folds nothing else in, and records a `SliceCollision` hotspot naming both handlers:

> ⚠ `event-model://wolverine/ describes two slices named 'OrderPlaced' with different handlers -- kept Shipping.OrderPlacedHandler, not folded: Billing.OrderPlacedHandler. Give each its own name, e.g. by declaring its Domain.`

The two handlers ride on `WinningClaim` and `LosingClaim` with `Role = HandlerType`, just like a disagreement. The usual fix is to [declare which module each handler belongs to](/event-modeling/declaring#modules-are-domains).

::: info
It's only a collision when the **same** source (the same `Origin`) did it. Two *different* sources describing one slice with different handlers is normal -- Wolverine.HTTP deliberately names an endpoint's slice for its request type so the endpoint and the message handler for that command [become one slice](/event-modeling/descriptors#two-entry-points-to-one-command) with no hotspot at all. Any other pair of sources naming different handlers is an ordinary disagreement.
:::

## A query that writes is a hotspot

A `Query` slice reads and changes no state. If one emits events, starts a stream or publishes a message, the slice carries a `PatternViolation` hotspot naming the offending role:

> ⚠ `EmittedEvents: a Query slice changes no state, but this one claims IncidentViewed`

You never write this one either. It's computed from the slice's roles on every read and exposed on `EventModelSliceDescriptor.PatternViolations`, not stored in `Hotspots`, so it disappears once the code or the model is fixed. `hotspot.Role` says which role broke the rule.

## An undeclared refusal is a hotspot

A command slice declares the ways it can refuse with `Refuses("Course is full")`, and Bobcat's generated specifications fill the same `RejectionReasons` from what the specs actually refuse with. The two union: a reason is vocabulary, not a competing fact. But when a specification refuses for a reason the slice's declared list does not carry, the merge records an `UndeclaredRejection` hotspot naming it:

> ⚠ `A specification refuses with 'Student already enrolled', which the slice does not declare. Declare it with Refuses("Student already enrolled")`

It is raised only against a non-empty declared list: a model that declares no reasons has not said anything the specs could contradict, and takes theirs silently. The derived rung never claims a reason, because that would mean reading method bodies, so there are no false disagreements against the code. A spec source that knows which specification refused sets `SpecificationIdentity` on the hotspot.

## A field from nowhere is a question

With [shapes](/event-modeling/declaring#fields) on the model, the merge can ask where each field's value comes from. An `IncompleteInformation` hotspot is a view field that matches no field of an event the view consumes or a read model it reads (`Reads<T>()`), by name or mapping, or an emitted-event field that comes from none of the slice's sources (the command, the aggregate, an event the slice consumes, a read model it reads) and is not a `[Generated]` value:

> ⚠ `OrderSummary.ShippedAt comes from none of the events the view consumes (OrderPlaced). Map it with Field("ShippedAt").From<…>(…), name the events that build it up with Field("ShippedAt").AccumulatedFrom<…>(), or consume the event that carries it`

> ⚠ `OrderPlaced.Channel comes from none of the slice's sources (PlaceOrder, Order). Map it with Field("Channel").From<…>(…), name what it is worked out from with Field("Channel").AccumulatedFrom<…>(), mark it [Generated], or add it to the command`

A field built up from several events -- a list of items, a running total -- has no one field to map from: declare the events that feed it with [`AccumulatedFrom<T>()`](/event-modeling/declaring#fields-built-up-from-several-events) and the question goes away once one of them is a source of the slice.

The list in parentheses is every source the slice has. A view that reads another read model, a view built from a view, names it too: `comes from none of the events the view consumes or the read models it reads (OrderPlaced, CustomerProfile)`.

It is graded as a question, like prose, never as a disagreement: nobody claimed anything wrong, the board just has not said. So it lives on `EventModelDescriptor.IncompleteInformation`, computed on every read and never stored, with `SliceName` and `Field` as the structured form, and the canvas marks the field rather than drawing a sticky. It is asked only of a slice with a `Declared` or `Specified` rung; a purely derived model gets none, because there the code is the answer.

## A rule with no example is a hotspot

A slice declares its [rules](/event-modeling/declaring#rules-and-questions) with `Rule("...")`, and a specification claims one by its text. A declared rule that no bound specification claims is an `UnclaimedRule` hotspot:

> ⚠ `The rule 'An incident has one assignee at a time' has no example: no specification claims it`

In Example Mapping a rule card with nothing under it is a rule nobody has finished thinking about, and that's all this says. A pending specification counts as an example. Whether the examples pass is run evidence and isn't this hotspot's business.

You never write this one. It's computed on `EventModelSliceDescriptor.RuleHotspots` on every read, like `PatternViolations`, and never stored in `Hotspots`, so it goes away the moment a specification claims the rule. The canvas marks the rule where it draws the rule; there's no sticky. `hotspot.Rule` names the rule.

## An undeclared rule is a hotspot

The other direction: a specification claims a rule the slice does not declare. That's an `UndeclaredRule` hotspot, on the same `RuleHotspots`:

> ⚠ `A specification claims the rule 'An agent holds at most five open incidnets', which the slice does not declare. Declare it with Rule("An agent holds at most five open incidnets"), or correct the claim`

Rules and claims are matched by text, trimmed and otherwise exact, so this is also what a typo in a claim looks like. That's on purpose. `hotspot.Rule` is the claimed text and `hotspot.SpecificationIdentity` is the first specification claiming it.

It's raised only against a slice that declares at least one rule, the same rule an [undeclared refusal](#an-undeclared-refusal-is-a-hotspot) follows. A slice that declares none hasn't said anything a claim could contradict, and the claimed rules still show on its `ExampleMap`, marked as not declared.

## A question is the red card

`Question("...")` on a slice is Example Mapping's red card: something nobody in the room could answer.

It isn't a new kind of hotspot. A [prose hotspot](#prose-hotspots) already means "the open question that has no specification behind it yet", so a question is a `Prose` hotspot with `IsQuestion` set, and the canvas draws that one as a red question card and counts a slice's questions in its header. A viewer that has never heard of `IsQuestion` draws the note it always drew.

Like any prose hotspot, nothing retires it but you. The questions are also on `slice.ExampleMap.Questions`, beside the rules.

## Many rules is not a hotspot

A slice with five rules or more (`ExampleMapDescriptor.SplitCandidateRuleCount`) sets `ExampleMap.IsSplitCandidate`, and the canvas shows a muted `split?` in the slice header. It's the Example Mapping heuristic that a story needing a table full of rules is more than one story.

It's a flag and not a hotspot because nothing is wrong and nothing is unknown. Every hotspot on this page is either a question somebody has to answer or two things that don't agree. This is a suggestion to look again, and if it were magenta it would teach people to ignore magenta.

## An inferred hint is a hotspot

A hint marked with [`Inferred()`](/event-modeling/declaring#marking-a-guess) is a guess, usually a board import's, and each one is an `InferredHint` hotspot:

> ⚠ `Against Appointment is inferred: a guess, not a decision. Decide it, then delete .Inferred()`

It's there so a guess can't quietly turn into a decision. Without it, a scaffold or a spec writer reads `Against<Appointment>()` and has no way to know nobody chose it.

**It goes when the marker goes, and not before.** When the code shows up and decides against the same aggregate, the hotspot stays and changes what it asks for:

> ⚠ `Against Appointment is inferred, and the Derived model agrees. Delete .Inferred() to confirm it`

That's deliberate. In a definition-first flow the code is scaffolded *from* the model, so the code agreeing with a guess is often just the guess read back. If agreement cleared the hotspot, running the scaffold would turn every guess into a decision without anybody looking. `slice.IsConfirmed(hint)` tells you which state a marker is in.

When the code says otherwise, the merge records the usual [source disagreement](#a-source-disagreement-is-a-hotspot) and the marker says so too:

> ⚠ `Against Appointment is inferred, and the Derived model says otherwise. Correct it, then delete .Inferred()`

You never write this hotspot. It's computed on `EventModelSliceDescriptor.InferredHintHotspots` on every read, one per entry of `InferredHints`, and it draws as a sticky in the slice's wireframe lane like a pattern violation does. `hotspot.Role` names the role the hint fills.

## Prefer the pending spec

::: tip
Prose is the escape valve, not the default.
:::

The two forms have very different lifecycles:

- A **pending-specification** hotspot is evidence. It appears because a real spec is failing or unbound, and it disappears the moment that stops being true. It cannot lie to you.
- A **prose** hotspot is a note. Nothing retires it but you. Six months on, a stale prose hotspot describing a question the team settled long ago is worse than no hotspot at all, because it teaches people to ignore the magenta ones.

So the moment a question becomes sharp enough to name a scenario, promote it: write the pending spec, `LinksToSpecification` it, and delete the prose line. `"Can an incident be closed before the customer acknowledges the resolution?"` becomes `"Close Incident/Rejects an incident with no acknowledged resolution"`, and from then on the model tracks it for you.

## Reading them back

Both kinds arrive on the assembled descriptor, tagged with their origin:

<!-- snippet: sample_assembling_the_event_model -->
<a id='snippet-sample_assembling_the_event_model'></a>
```cs
// Ask every registered source — Wolverine's chains, the Bobcat generator, your
// overlays — for its view, then fold them into one descriptor per model name
var models = await EventModelDiscovery.AssembleAsync(services);

var helpdesk = models.Single(x => x.Name == "Helpdesk");

foreach (var slice in helpdesk.Slices)
{
    Console.WriteLine($"{slice.Domain}/{slice.Name}: {slice.Pattern}");

    foreach (var hotspot in slice.Hotspots)
    {
        Console.WriteLine($"  ⚠ {hotspot.Origin}: {hotspot.Text}");
    }
}

// Questions that belong to the model rather than to one slice
foreach (var hotspot in helpdesk.Hotspots)
{
    Console.WriteLine($"⚠ {hotspot.Text}");
}
```
<sup><a href='https://github.com/JasperFx/jasperfx/blob/master/src/DocSamples/EventModeling/EventModelUsageSamples.cs#L43-L67' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_assembling_the_event_model' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

`HotspotOrigin` tells them apart; `SpecificationIdentity` is populated only for the pending-spec form (and an undeclared refusal or an undeclared rule whose spec is known), `Role` / `WinningClaim` / `LosingClaim` only for a source disagreement, `ServiceName` / `CollapsedModelNames` only for a model collapse, `SliceName` only for the computed ones that have to say which slice they mean (with `Field` for an incomplete-information question and `Rule` for the two rule hotspots), `BoundaryReadType` only for a boundary disagreement, and `IsQuestion` only for a question. The rule hotspots, the inferred hints, the boundary disagreements and the pattern violations aren't in `slice.Hotspots` at all: read `slice.RuleHotspots`, `slice.InferredHintHotspots`, `slice.BoundaryDisagreements` and `slice.PatternViolations` for those. Hotspots from different sources are unioned and deduplicated on origin plus text — so prose and a pending spec that happen to share a string stay two distinct hotspots, because they mean two different things.
