# Build Diagnostics

The source generator in `JasperFx.Events` writes the dispatch code for your projections and aggregates at build time. When it finds something it can't generate, or something that would compile and then quietly do the wrong thing at runtime, it tells you at build time with a `JFXEVT` diagnostic instead of leaving you to find out in production.

You don't install anything for these. The generator and its analyzers ship inside the `JasperFx.Events` package, so anything that references Marten, Polecat or Fisher gets them.

## Projections and aggregates

| Id | Severity | What it means | What to do |
|---|---|---|---|
| <a id="jfxevt002"></a>`JFXEVT002` | Warning | The generator can't work out the identity type of an aggregate. | Add an `Id` property, or mark the identity member with `[AggregateIdentity]`. |
| <a id="jfxevt003"></a>`JFXEVT003` | Error | A projection whose dispatcher has to be generated into the class itself isn't `partial`. | Mark the class `partial`. See [Projection Apply Dispatch](/codegen/projection-apply-dispatch) for exactly which projections need it. |
| <a id="jfxevt005"></a>`JFXEVT005` | Info | An event projection's `ApplyAsync` writes a document through a call whose document type the generator can't name, so that type isn't registered as a published type. The store still creates its storage on demand, but schema creation, the known document types and rebuild teardown won't know about it ahead of time. | Call the session with a concrete document type. |
| <a id="jfxevt006"></a>`JFXEVT006` | Warning | An event projection writes documents from its `ApplyAsync` override but isn't `partial`, so the generator can't register them as published types. Nothing fails at runtime, but the ahead-of-time surfaces come up short as with `JFXEVT005`. | Declare the projection `partial`, or register the types with `RegisterPublishedType`. |
| <a id="jfxevt007"></a>`JFXEVT007` | Error | A boundary aggregate has no `Evolve` method and no conventional `Apply` or `Create` methods, so there's nothing to fold events with, and `FetchForWritingByTags<T>()` would fail the first time it's called. It's reported on a `[BoundaryAggregate]` type, and on any use that makes a type a boundary model: a `[DcbModel]`, `[BoundaryModel]` or `[ReadDcbModel]` parameter, an `IEventBoundary<T>` parameter, or a `FetchForWritingByTags<T>()` or `AggregateByTagsAsync<T>()` call. The message names that use. | Add an `Evolve` method or the conventional methods. |
| <a id="jfxevt008"></a>`JFXEVT008` | Warning | An aggregate is an open generic type, or nested behind `private` or `protected`, so no generated evolver can name it. Nothing is generated for it. | For a nested type, make it and its containing types `internal` or `public`, or dispatch it from a `partial` projection declared beside it. For an open generic, the generator builds an evolver for each closed form it sees used, for example from `Snapshot<Order<Guid>>()` or a projection over a closed form. The warning stays quiet when something else in the compilation already covers the type. |
| <a id="jfxevt009"></a>`JFXEVT009` | Warning | A conventional handler (`Apply`, `Create`, `ShouldDelete`, `Project`, `Transform`, or a single-argument event constructor) isn't public. Generated dispatch only calls public members, so the projection compiles, runs, and never applies that event. | Make it `public`. If it's really a private helper that happens to share the name, rename it or mark it `[JasperFxIgnore]`. |
| <a id="jfxevt019"></a>`JFXEVT019` | Error | A `[DcbTag]` member on an event can't be read: it's static, private or protected, a write-only property, or its type isn't accessible in the assembly. The generated tag reader can't read it, and the runtime refuses the same member. | Put `[DcbTag]` on a public or internal instance property or field. On a record parameter, write `[property: DcbTag]`. See [DCB tags](/events/dcb-tags). |
| <a id="jfxevt021"></a>`JFXEVT021` | Warning | A `[DcbTag]` member's type is a single-value wrapper around something a tag can't hold, such as a `decimal` or a `DateTime`. Tag type discovery skips it, and a store refuses it if you register it by hand. | Wrap a `string`, `Guid`, `int`, `long`, `short` or `DateOnly` instead. See [Tag value types](/events/dcb-tags#tag-value-types). |
| <a id="jfxevt022"></a>`JFXEVT022` | Warning | A type is used as a DCB boundary model, by one of the uses `JFXEVT007` lists, but it's declared in another assembly and has neither `[BoundaryAggregate]` nor an `Id`. The generator infers a boundary aggregate only from a use in the type's own assembly, because that's the only place the runtime looks for its evolver, so nothing is generated for it and fetching it by tags fails with `No source-generated dispatcher found`. | Mark the type `[BoundaryAggregate]` in its own assembly. See [Boundary models](/events/dcb-tags#boundary-models). |
| <a id="jfxevt020"></a>`JFXEVT020` | Error | A value type (`struct` or `record struct`) is used as an event-sourced aggregate: registered with `Snapshot<T>()` or a similar call, named by an aggregate parameter such as Wolverine's `[WriteAggregate]`, folded by a projection, or declared as a `record struct` with `Apply`, `Create` or `Evolve` methods. Marten, Polecat and Fisher only support reference-type aggregates, so nothing is generated for it. Before this diagnostic the build failed with `CS0535` inside the generated evolver instead. | Declare the aggregate as a `class` or a `record` (`record class`). |

`JFXEVT008` arrived in 3.4.0, `JFXEVT009` in 3.5.0, `JFXEVT019` in 3.21.0, `JFXEVT021` in 3.31.0 and `JFXEVT022` in 3.34.0. Each is the generator telling you about code that built and silently did nothing before, so an upgrade can surface them on code that "worked".

## Natural keys

These are all errors, added in 3.13.0. The runtime refuses the same setups when the projections are registered, so the diagnostics just move that failure up to build time.

| Id | What it means |
|---|---|
| <a id="jfxevt010"></a>`JFXEVT010` | An aggregate owns more than one natural key. It can own one, and map any number. |
| <a id="jfxevt011"></a>`JFXEVT011` | Two natural keys on one aggregate have the same type. Each key needs its own type. |
| <a id="jfxevt012"></a>`JFXEVT012` | A mapped natural key names its own aggregate as its source. |
| <a id="jfxevt013"></a>`JFXEVT013` | The source projection of a mapped natural key doesn't own a natural key. |
| <a id="jfxevt014"></a>`JFXEVT014` | A mapped natural key's source is itself a mapped key. Mapped keys can't be chained. |
| <a id="jfxevt015"></a>`JFXEVT015` | A mapped natural key doesn't have the type of its source's natural key. |
| <a id="jfxevt016"></a>`JFXEVT016` | A key type named on a Wolverine model attribute (`[WriteAggregate<TKey>]`, `[ReadAggregate<TKey>]`, `[WriteModel<TKey>]`, `[ReadModel<TKey>]` or `NaturalKey = typeof(TKey)`) isn't one of the aggregate's natural keys. |
| <a id="jfxevt017"></a>`JFXEVT017` | A key type is named as `TKey?`. Name it by its non-nullable type. |

When a mapped key has the wrong type for its source and that type is also the type of the aggregate's own key, you get only `JFXEVT015`, not `JFXEVT011` as well. Fixing the type fixes both.

### A key that no event sets: `JFXEVT018` (opt-in) {#jfxevt018}

`JFXEVT018` is a warning for an owned `[NaturalKey]` that nothing in the project sets: no `[NaturalKeySource]` method on the aggregate or its projection, and no `NaturalKeyFor()` call. The runtime refuses this when the projection is registered, with "The natural key ... is never set by any event".

It's **off by default**, because a registration can sit where the analyzer can't see it. Another assembly might declare the projection or call `NaturalKeyFor()`, a referenced library might do it in generic code, or code might add a mapping through `IAggregateProjection.NaturalKeyDefinition`. Any of those would make the warning wrong. So turn it on only in a project that holds every natural key registration for the aggregates it declares:

```ini
# .editorconfig or .globalconfig
dotnet_diagnostic.JFXEVT018.severity = warning
```

Even when it's on, it stays silent whenever the project could set the key in a way it can't trace to one aggregate. That covers a `[NaturalKeySource]` method on a generic projection base, a `NaturalKeyFor()` call in generic code, and any direct `NaturalKeyDefinition.AddOrReplaceMapping()` call.

## Making sure the generator ran at all

None of the diagnostics above can fire if the generator never ran, for example because a project reference excludes the `analyzers` asset. To fail the build in that case, opt in per project:

```xml
<JasperFxEventsRequireSourceGenerator>true</JasperFxEventsRequireSourceGenerator>
```

<a id="jfxevt900"></a>The build then fails with `JFXEVT900` when no `JasperFx.Events.SourceGenerator` analyzer is attached to the project. See [Projection Apply Dispatch](/codegen/projection-apply-dispatch#telling-the-generator-never-ran-from-the-generator-declined-your-type) for why it's opt-in.

<AiSkillCallout covers="JFXEVT002, JFXEVT003, JFXEVT005, JFXEVT006, JFXEVT007, JFXEVT008, JFXEVT009, JFXEVT010, JFXEVT011, JFXEVT012, JFXEVT013, JFXEVT014, JFXEVT015, JFXEVT016, JFXEVT017, JFXEVT018, JFXEVT900" />
