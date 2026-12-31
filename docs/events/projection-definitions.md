# Projection Definitions and the CI Check <Badge type="tip" text="3.44" />

Whether a change to a projection needs a rebuild is usually decided by a person who remembers to bump `Version`. Forget it, and the documents written before the change stay as they were, without a warning. Bump it when it wasn't needed, and you pay for a new table and a full replay.

A projection's *definition* is what JasperFx knows about a projection without running it. Two definitions can be compared, and the comparison says what the change needs:

| Answer | Meaning |
|---|---|
| Nothing | The stored documents are as the new code would build them |
| Unknown | Nothing that could be compared needs a rebuild, but something couldn't be compared, such as the code of a class that was renamed |
| Backfill a member | Only members were added to the document |
| Re-fold | A handler, a mapping or a member that the documents still carry changed. Build the documents again from their events |
| New version | The structure changed in a way that affects every document |

The `projections definitions` command writes the definitions of every projection in your application to a file that you check in, and compares a build with that file. It runs in CI, and it needs no database. The command's earlier name, `projections fingerprint`, still works.

## What is in a definition

A definition is a list of readable components for one projection name and version. It isn't one hash, so a comparison can say which part changed.

**Structure** is read from types and member signatures when the definition is asked for:

- the kind of projection and its lifecycle
- the document type and its members with their types, walked into the member types you declared yourself
- the identity type, and how one identity's events are found
- the handled event types, each with its kinds of handler (`Create`, `Apply`, `ShouldDelete`, `DeleteEvent`, `Project`)
- for a multi-stream projection, the kind of identity rule for each event type (`Identity`, `Identities`, `IdentityFromStream`, `IdentityFromTag`, `FanOut`, a custom grouping)
- the stream type filter and `IncludeArchivedEvents`, when they are set
- the [number of shards](/events/projection-shards), when there is more than one
- for a composite, its stages, the event types it is limited to with `IncludeType<T>()`, and one definition per member
- for a member of a composite, the version it was given itself, because a store may give every member the composite's version
- what a projection says about the documents it reads, with `Options.ReadsDocumentsOf<T>()`, `Options.ReadsNoOtherMember()` or `Options.UpstreamStateIsEnough`. This needs nothing when it changes

**Code** is hashed by the JasperFx.Events source generator when you compile:

- one hash per handler method, such as `Apply(OrderShipped)`, and one each for overrides of `EnrichEventsAsync` and `RaiseSideEffects`
- one hash named `options` for the statements in a projection's constructor that only decide how it runs, see [below](#changes-that-need-nothing)
- one hash named `class` for everything else in the class: the rest of the constructor with its `Identity<T>(...)` lambdas, fields, properties and helper methods

The generator hashes projection classes, self-aggregating types, event projections and, from 3.44 on, custom groupers and slicers that are written in C#. It also hashes the class of the document that a projection builds, with its base classes, whether it has handlers or not. A static factory, a computed property, an initializer or a nested class in there decides what is stored as much as a handler does. The document's class has to be in the same project as the projection. When it isn't, and its signatures show that it has code, the definition says that this code wasn't seen. A hash covers the code without whitespace and comments, so reformatting a file changes nothing. Renaming a local variable does change it.

The version is in none of the hashes, because the definition holds it by itself. That goes for `[ProjectionVersion(2)]` and for `Version = 2;` directly in a constructor, so a new version alone isn't a change to the class. The version stays in the hash of a class that also reads it, for example in `if (Version > 1)`, or whose base class does, because then it decides something. The same goes for a class with a base class from another project, unless that is a framework's, and for a version that isn't written as a number in the constructor. A constant declared in the class, `const uint Current = 2;`, is part of the class like any other field. In code, `ProjectionDefinition.ReadsVersion` tells you whether a projection reads its version or whether that can't be seen.

Nothing reads a method body at runtime. The hashes are written into your assembly as `[assembly: ProjectionCodeHash(...)]` attributes, and nothing looks at them until a definition is asked for.

## The command

Print the definition of every projection:

```bash
dotnet run -- projections definitions
```

Write them to a lock file, and check the file in:

```bash
dotnet run -- projections definitions --write projections.lock.json
```

Compare the build with the lock file. The command exits with a non-zero code when they differ:

```bash
dotnet run -- projections definitions --check projections.lock.json
```

The output names each projection that changed, the components that changed, and the answer:

```text
2 of 3 projection definition(s) differ from the lock file.

CustomerTotals (version 1): Re-fold
  changed  code:CustomerTotalsProjection:Apply(OrderPlaced, CustomerTotals): c8469836029b4e9b -> 014fa13a65d899b2
  Re-fold if behaviour changed: code:CustomerTotalsProjection:Apply(OrderPlaced, CustomerTotals) changed and the structure is the same. The check cannot tell a refactor from a change in behaviour, and a rename trips it too.
  Recommendation: A new version or a rebuild, unless the change gives the same documents for the same events.

Order (version 1): Backfill a member
  changed  code:Order:Apply(OrderShipped): 79f1b9ab1359ff93 -> 3e45884a2b204122
  changed  code:Order:class: 28bae2f5a77435d5 -> 640f00b6d6047300
  added    document.member:ShippedCount = int
  Backfill a member: ShippedCount added, nothing removed. Changed with it: code:Order:Apply(OrderShipped), code:Order:class. This is advice: the check cannot tell whether the changed handlers only set the new member. Backfilling a member without a version bump is not available yet (marten#5632): re-fold the projection or bump its version.
  Recommendation: A new version or a rebuild.

Most needed: Re-fold.
```

Under each projection, a line that begins with `Recommendation:` says what to do about it in plain words:

- **For a composite**, how many members changed: `3 of 13 members changed, 10 are rebuilt without a change, as far as the definition shows.`
- **For a new version**, whether it was needed. A bump doesn't hide the rest: everything else is compared as if the version were the same, also for each member of a composite. When nothing else changed, the new version was probably not needed.
- **For added event types**, that only new events are affected when the store holds none of those types yet.

It never knows more than the definition does. "As far as the definition shows" means that a change in [one of these places](#what-it-does-not-see) would make it wrong.

By default any difference fails the check, also one that needs nothing, because the lock file no longer describes the build. `--fail-on` relaxes that:

| Option | Fails when |
|---|---|
| `--fail-on Any` | Anything differs. The default |
| `--fail-on Refold` | A change needs a re-fold or a new version |
| `--fail-on NewVersion` | A change needs a new version |

### Changes that need nothing

Two kinds of code are reported when they change, and need nothing by themselves:

- **`RaiseSideEffects`.** A rebuild runs no side effects, so it couldn't repeat them.
- **Options that only decide how a projection runs**, when the constructor sets them to a constant: `BatchSize`, `MaximumHopperSize`, `CacheLimitPerTenant`, `RebuildFlushThreshold`, `RebuildByIdentityPageSize`, `GateSideEffectsBehindPriorVersion`, `UpstreamStateIsEnough`, `HasOneUpstreamDocument`, and the calls of `ReadsDocumentsOf<T>()` and `ReadsNoOtherMember()`. Also `UseSliceIndex()`, without an argument, with `SliceIndexRetention.Full` or with `SliceIndexRetention.ForParking(TimeSpan.FromDays(30))`, and `KeepEverything()` and `CarryOverFromPreviousVersion()` after it.

Any other statement in a constructor counts as a change to the class, and the answer is *Re-fold*. That includes options that could change what is stored, such as `EnableDocumentTrackingByIdentity`, `TeardownDataOnRebuild`, `RerunCustomGroupingOnReplay()` or the place a projection starts from. It also includes a runtime option inside an `if`, or one that is set to the result of a method.

### No database

The command builds your application's host and never starts it. It asks each event store for its registered projections and for nothing else. No connection is opened, no schema is checked and no daemon runs, so a CI job without a database can run it.

### Accepting a change

An event store can also record definitions in its database, and report at startup when a projection changed without a version bump. Its documents are then a mix of two definitions, until the projection is rebuilt. When you know the documents are right as they are, for example after a refactor, accept the definition instead:

```bash
dotnet run -- projections definitions --accept CustomerTotals
```

This is the one mode that writes to a database. It asks before it changes anything, unless you pass `--yes`. `--database` names one database, and without it every database of the store is meant. A store that doesn't track definitions answers that it doesn't.

## Which members of a composite could keep their documents <Badge type="tip" text="3.44" />

A new version of a composite projection rebuilds every member, also the ones that didn't change. This report says which members could keep the documents they have, and gives the reason for each one that couldn't:

```bash
# Compare the build with a lock file. No database is opened
dotnet run -- projections definitions --keep-report --against projections.lock.json

# Compare the build with what each database has recorded
dotnet run -- projections definitions --keep-report
```

::: warning
It is only a report. Nothing is kept yet: a new version of a composite still rebuilds every member.
:::

```text
Orders 3 -> 4: 2 of 5 members could keep their documents.
Nothing is kept yet. This is only a report: a new version of a composite still rebuilds every member.
Couldn't keep them:
  Return   changed: Apply(ReturnReceived, Return)
  Region   reads Return (Identity<Updated<Return>>)
  Label    reads Return
Could keep them: Customer, Order
```

Compare with the lock file of the version that is deployed, so before you write the file again. The report takes the highest version below the one in this build. When there is none, it takes the same version, and tells you about the next one.

### When a member can't keep its documents

A member can keep them when nothing about it changed, and when the same is true for every member it is connected with.

- **It changed.** Its handlers, its document, its identity rules, its own version, or its stage when it's connected with other members. A new member has nothing to keep.
- **The composite changed** in a way that reaches every member, such as its event types.
- **It is connected with a member that is rebuilt.** Members that read each other's documents are kept together or not at all, in both directions and whatever their stages. During a rebuild, a member that reads kept documents would see them as they are at the end and not as they were at each event.
- **It can't be kept at all**: an event projection, a flat table projection, a projection that implements `IProjection` directly, a composite inside the composite, a member that is resolved from the application's container, or one whose code isn't in its definition.
- **The documents are a mix** of two definitions, because a projection changed earlier without a new version.

### Say what a member reads

Most reads can't be seen. A member that is given a session can load any document, and a member can read what a later stage writes. So as long as one member that could read says nothing, a change to any member means that no member can keep its documents. The report then names the members that say nothing, and how many could keep their documents at most.

Say it on the member's options, the same way as for [a rebuild by identity](/events/rebuilding-by-identity):

```cs
// It loads documents that another member writes
projection.Options.ReadsDocumentsOf<Customer>();

// Whatever it loads, no member of this composite writes it
projection.Options.ReadsNoOtherMember();
```

Nothing checks that this is true. Say it for every member that overrides `EnrichEventsAsync()`, `EvolveAsync()` or `DetermineActionAsync()`, or that is given a session in any other way. Adding it changes no document and needs no new version.

### What the report doesn't check

- anything a definition [doesn't see](#what-it-does-not-see)
- whether a database has caught up with the earlier version, or still has its tables
- whether the declarations are right

### Options

| Option | Default | Meaning |
|---|---|---|
| `--keep-report` | off | Write this report instead of the definitions |
| `--against <file>` | what the databases recorded | Compare with this lock file. No database is opened |
| `--json <file>` | not written | Also write the report to this file as JSON |
| `--projection`, `--store`, `--database` | all | Only this composite, event store or database |

Without `--against`, the event store has to record definitions in its database. The command only reads them.

The exit code is 0 when there is a report, whatever it says, and 1 when there is none. The JSON file says `"keepsDocuments": false` for as long as nothing is kept.

### From code

`IEventStore` has the same two reports, for a monitoring tool for example:

```cs
// Against definitions you have, from a lock file. No database is opened
var recorded = ProjectionDefinitionLock.ReadFrom("projections.lock.json");
IReadOnlyList<CompositeKeepReport> reports =
    store.CompositeKeepReports(recorded.Entries.Select(x => x.Definition));

// Against what one database has recorded, or every database for null
reports = await store.CompositeKeepReportsAsync(databaseIdentifier: null, token);
```

`CompositeKeepReport.Members` has the reasons as values (`CompositeKeepReasonKind`) and as text. `CompositeKeepReport.ToJson(reports)` is the JSON the command writes.

An event store that doesn't record definitions throws a `NotSupportedException` from `CompositeKeepReportsAsync()`. One that keeps the documents of some projections outside its own tables overrides `CompositeKeepReports()` and passes the reason as `whyNot` to `CompositeKeepReport.ForAll()`.

## For a monitoring tool <Badge type="tip" text="3.44" />

A console such as CritterWatch reads the recorded definitions and the unfinished rebuilds by identity through
`IEventStore` alone, without knowing the store. Each read has a property to ask first, which touches no database:

| Ask first | Then read | A store that answers false |
|---|---|---|
| `TracksProjectionDefinitions` | `FetchRecordedProjectionDefinitionsAsync(databaseIdentifier, token)` | Show it as "not tracked". The read throws a `NotSupportedException` |
| `SupportsRebuildByIdentity` | `FetchUnfinishedRebuildsByIdentityAsync(databaseIdentifier, token)` | It has no rebuilds by identity. The read throws a `NotSupportedException` |

Pass `null` for every database of the store, or one `IEventDatabase.Identifier`. An identifier that no database has is
refused with an `ArgumentException` that lists the others. Both only read.

### The recorded definitions

<!-- snippet: sample_fetch_recorded_projection_definitions -->
<a id='snippet-sample_fetch_recorded_projection_definitions'></a>
```cs
if (events.TracksProjectionDefinitions)
{
    foreach (var recorded in await events.FetchRecordedProjectionDefinitionsAsync(null, Cancellation))
    {
        foreach (var definition in recorded.Definitions)
        {
            Console.WriteLine($"{recorded.DatabaseIdentifier} {definition.Name} v{definition.Version}: " +
                              (definition.IsMixed ? definition.Change!.AnswerLabel : "unchanged"));

            foreach (var member in definition.Members)
            {
                Console.WriteLine($"  {member.Name}: {member.Documents}");
            }
        }

        // Registered here, and not started in that database since it began to record definitions
        foreach (var key in recorded.NotRecorded) Console.WriteLine($"  not recorded: {key.Name} v{key.Version}");
    }
}
```
<sup><a href='https://github.com/JasperFx/jasperfx/blob/master/src/InMemoryEventStoreTests/monitoring_definitions_and_unfinished_rebuilds.cs#L69-L91' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_fetch_recorded_projection_definitions' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

You get one `DatabaseProjectionDefinitions` for each database:

- `Definitions` holds a `RecordedProjectionDefinition` for each name and version the database has recorded: the
  definitions `Clean`, `Current` and `History`, when each was stored, and `IsMixed`.
- `NotRecorded` lists the projections of this build that the database has no definition of yet.

For a mixed projection, `Change` says what changed, as values, so nobody has to read text:

| Member | Meaning |
|---|---|
| `Answer`, `AnswerLabel` | What the change needs: `Nothing`, `Unknown`, `BackfillMember`, `Refold` or `NewVersion`, and its label |
| `Caveat` | The answer, why, and how far to trust it |
| `Recommendation` | What to do about it, in one line |
| `Changes` | Each component that differs, with its key, its values before and after, and what it needs |
| `Notes`, `CodeCompared` | What was not compared, and why |
| `Members` | For a composite, the same for each member that changed |

For a composite, `Members` has an entry for each member: whether its definition changed since the composite's
documents were last fully built (`IsMixed`), and what became of its documents when the composite got the version it
has (`Documents`):

| `Documents` | Meaning |
|---|---|
| `New` | The database has no earlier version of the composite, or the member wasn't in it |
| `Rebuilt` | The member was rebuilt with the composite |
| `Kept` | The member is the same as in the earlier version, and the store let it keep its documents |

`Kept` is told from the recorded definitions and from `IEventStore.KeepsUnchangedMembersOf(composite)`, nothing looks
at the tables. A store that rebuilds every member with its composite, as Marten 10.8 does, reports every member as
`Rebuilt`.

### Unfinished rebuilds by identity

<!-- snippet: sample_fetch_unfinished_rebuilds_by_identity -->
<a id='snippet-sample_fetch_unfinished_rebuilds_by_identity'></a>
```cs
if (events.SupportsRebuildByIdentity)
{
    foreach (var rebuild in await events.FetchUnfinishedRebuildsByIdentityAsync(null, Cancellation))
    {
        Console.WriteLine($"{rebuild.DatabaseIdentifier} {rebuild.ProjectionName} v{rebuild.Version} " +
                          $"({rebuild.IdentitySource}): {rebuild.Status.State}, " +
                          $"{rebuild.Status.Completed} of {rebuild.Status.Total} done, {rebuild.Status.Failed} failed");
    }
}
```
<sup><a href='https://github.com/JasperFx/jasperfx/blob/master/src/InMemoryEventStoreTests/monitoring_definitions_and_unfinished_rebuilds.cs#L172-L184' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_fetch_unfinished_rebuilds_by_identity' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Each `UnfinishedRebuildByIdentity` is one projection that started a rebuild by identity and didn't finish it, abandoned
ones included. It has the database, the projection's name and version, the tenant of the shard under tenant-partitioned
events, the composite it is a member of, and how it finds the events of an identity (`IdentitySource`, null when no
projection of this build has that name). `Status` is how far it is: its state, how many identities were queued, done
and failed, when it started and when its last page was written, for all tenants together.
`IEventDatabase.ReadRebuildByIdentityPlansAsync(shard)` has each tenant's.

A shard with an unfinished rebuild doesn't start until the rebuild is resumed or started again. See
[rebuilding by identity](/events/rebuilding-by-identity).

## The lock file

The file is JSON, written the same way on every machine: keys in order, one component per line, line feeds.

```json
{
  "format": 1,
  "projections": [
    {
      "store": "marten://main/",
      "name": "CustomerTotals",
      "version": 1,
      "scheme": 2,
      "code": "visible",
      "components": {
        "code:CustomerTotals:class": "3f0c5a7be21d9948",
        "code:CustomerTotalsProjection:Apply(OrderPlaced, CustomerTotals)": "c8469836029b4e9b",
        "code:CustomerTotalsProjection:class": "8ab3bfa636d5f820",
        "document": "CustomerTotals",
        "document.member:Id": "string",
        "document.member:Total": "decimal",
        "event:OrderPlaced": "Apply",
        "identity": "string",
        "identity.access": "ScanOnly",
        "identity.rule:OrderPlaced": "Identity",
        "kind": "MultiStreamProjection",
        "lifecycle": "Async"
      }
    }
  ]
}
```

A pull request that changes a projection and leaves the lock file alone fails the check. The author then does what the answer asks for, and writes the lock file again. The diff of the lock file shows the reviewer what kind of change it is.

### Files written by an earlier version

How a definition is computed can change from one version to the next. JasperFx 3.44.0 does it differently from its alphas, the first versions that had definitions: it hashes the class of the document, keeps the options and the side effects apart from the rest of the class, leaves the version out of it, and adds the event types of a composite and the versions of its members. A definition says how its code was hashed (`"scheme": 2`), and hashes of two schemes are never compared.

So the first check with 3.44.0 against a file that an alpha wrote fails once, with one paragraph for all projections:

```text
0 of 3 projection definition(s) match the lock file.

3 projection definition(s) were recorded by another version of JasperFx.Events, which hashes code differently: CustomerTotals, Order, Tracking.
Their structure is the same. Whether their code changed can't be told, so write the file again from code that is deployed, and compare your changes with that.
```

It is an *Unknown* answer, so it doesn't fail with `--fail-on Refold` or `--fail-on NewVersion`. Upgrade JasperFx and write the file again in a change of its own, before you change a projection. The structure is compared all the same, and a change there is reported as always.

A projection whose code isn't hashed at all has no scheme. When only the event types of a composite or the versions of its members are missing in the file, the check passes, and prints a line that asks you to write the file again.

An event store that records definitions does this by itself, when the projection starts. It records the definition anew, says so once, and doesn't take the documents for a mix. That holds as well for a store that refuses a changed projection. Documents that were a mix before the upgrade stay one until they are rebuilt or accepted.

## From a test

The same check runs from a unit test. It needs the event store built, and no database:

```cs
using JasperFx.Events.TestSupport;

[Fact]
public void projections_match_the_lock_file()
{
    // The lock file sits beside this test file
    theHost.Services.AssertProjectionDefinitionsMatch("projections.lock.json");
}
```

`AssertProjectionDefinitionsMatch()` is also an extension method on `IEventStore`. A relative path is read from the directory of the test's source file. When the definitions differ, it throws a `ProjectionDefinitionMismatchException` with the report the command prints.

To write the file again, run the test once with the environment variable `JASPERFX_UPDATE_PROJECTION_LOCK=true`, as you would for a snapshot test.

## How far to trust each answer

The answers are a worst case, and they aren't equally reliable.

- **Nothing** is reliable for what a definition holds. See [what it does not see](#what-it-does-not-see).
- **Unknown** means you have to decide. A projection class was renamed or moved, its code was hashed in only one of the two builds, or the earlier definition holds nothing about the projection. If only a name changed, nothing is needed. The change of a projection from `Inline` to `Async` is unknown too: without progress, it starts at the first event and applies every event again to the documents that are there. Call `SubscribeAsInlineToAsync()` on its options when nothing else changed. An unknown answer fails a check by default, and not with `--fail-on Refold` or `--fail-on NewVersion`.
- **New version** is exact for structural changes: the type of a document member, the identity type, an identity rule, a handler that was removed, the document type, the stream type filter. Every document is affected. Whether you bump the version or rebuild in place is your choice.
- **Re-fold** for a changed handler body can't tell a refactor from a change in behaviour. It also fires on a rename. The text says "re-fold if behaviour changed".
- **Re-fold** for a removed or renamed document member is exact: the stored documents still carry the old member. Old JSON still reads.
- **Backfill a member** is advice. The check can't tell whether the handlers that changed only set the new member. Backfilling a member without a version bump isn't available yet, so the advice printed is to re-fold or to bump the version.
- **Added event types** need nothing when the store holds no events of those types, and a re-fold otherwise. The check has no database, so it prints both.

When part of a projection's code wasn't hashed, the comparison says "code not compared" and answers from the structure alone. It never passes in silence: a projection whose code was visible when the lock file was written and isn't visible now is reported as a difference.

## What it does not see

A change in one of these places changes no component:

- a method in another class that a handler or the document calls: a helper, an extension method, a service, a base class or a helper that several groupers share
- the class of a document's member, such as the address of an order. Its members and their types are in the structure, the code of a computed property isn't
- the code of a document's class that is declared in another project than its projection. When it can be seen that there is code, the definition says so
- a base class in a framework assembly, such as your event store's `SingleStreamProjection<TDoc, TId>`
- a lambda that is passed where the projection is registered, outside the class
- serializer settings and upcasters
- F# code

These projections get their structure and the marker `"code": "not visible"`, with the reason in `codeNotes`:

- a projection that implements `IProjection` directly
- a projection or an aggregate in an assembly that was built without the source generator, or with a version that doesn't hash code yet
- anything that isn't C#

The definition of an event projection doesn't hold the documents it writes yet. Subscriptions have no definition, because they write no documents. Live aggregations have none either, because nothing is stored.

::: warning
The check is as good as the habit around it. Every refactor of a handler trips the code hash. If a team learns to write the lock file again without reading the report, the check is worth nothing. So let CI publish the report where a reviewer reads it, and don't make it fail the build: run `--check` in a step that may fail, or with `--fail-on NewVersion`. For an event store that can record definitions at runtime, start with the mode that warns.
:::

## A replay test for what no hash can see <Badge type="tip" text="3.44" />

A hash says that code changed. It can't say whether the documents did, and it is blind to helpers, services and data. A test that replays recorded events says exactly that:

1. Record a few real streams, with everything personal removed, and check them in. Take the ones with the unusual events: cancelled, corrected, merged.
2. In the test, append them to an empty store, run the projections, and load every document they built.
3. Compare **whole documents** as JSON with a file that is checked in, not a few properties of them. A change you didn't think of is the one you are looking for.

```cs
[Theory]
[InlineData("cancelled-order")]
[InlineData("merged-customers")]
public async Task the_documents_are_the_same(string recording)
{
    // Your own helpers: append the recorded streams, run the daemon until it has caught up,
    // and write every document as indented JSON in the order of their ids
    await theStore.AppendRecordedStreams($"recordings/{recording}.events.json");
    await theStore.RunProjectionsToTheEnd();
    var documents = await theStore.AllDocumentsAsJson();

    documents.ShouldBe(await File.ReadAllTextAsync($"recordings/{recording}.documents.json"));
}
```

When the test fails, the diff of the two files shows what the change does to a document. When it is intended, write the file again and give the projection a new version. When the definition reports a change and this test still passes, the change was probably a refactor, as far as the recorded streams go.

## For an event store

This is what an event store needs from JasperFx.Events to record definitions and to notice a change at runtime. Everything is in the namespace `JasperFx.Events.Projections.Definitions`.

**The definitions of this build.** `IEventStore.ProjectionDefinitions()` returns one `ProjectionDefinition` for every registered projection. A store built on `IEventStore<TOperations, TQuerySession>` answers from its async shards without a change. A store with inline projections overrides it from its projection graph, which lists all of them:

```cs
IReadOnlyList<ProjectionDefinition> IEventStore.ProjectionDefinitions()
    => Options.Projections.ProjectionDefinitions();
```

`ProjectionDefinition.For(source)` builds the definition of one projection. Nothing is computed until one of these is called, and none of them touches a database.

A store's own projection type adds what only it knows by implementing `IProjectionDefinitionSource`:

```cs
void IProjectionDefinitionSource.DescribeDefinition(ProjectionDefinitionBuilder builder)
{
    builder.Set("table", TableName);
    builder.CodeOfProjection(GetType());
}
```

**The form to store.** `ProjectionDefinition.ToJson()` and `ProjectionDefinition.FromJson()`. The name and the version are the key. The JSON is the same text for the same definition.

**The comparison.** `ProjectionDefinitionComparison.Compare(stored, current)` returns:

| Member | Meaning |
|---|---|
| `Status` | `Same`, `Changed`, `Added` or `Removed` |
| `Answer` | `Nothing`, `Unknown`, `BackfillMember`, `Refold` or `NewVersion` |
| `Changes` | Each component that differs, with its values before and after |
| `BesidesTheVersion` | When the version differs: the comparison of everything else, as if it didn't. `Changes` and `Members` hold what it found too |
| `Recommendation` | The line for a person who doesn't read components |
| `OnlyTheFormatDiffers` | The two were recorded by versions that hash code differently, and their structure is the same |
| `CodeCompared` | False when a code half is missing or the hashing scheme differs |
| `DependsOnStoredEvents`, `AddedEventTypes` | The answer is `Refold` only because event types were added. `WithStoredEvents(bool)` settles it once the store knows whether it holds such events |
| `Advice`, `Notes`, `Describe()` | The text, with how far to trust the answer |

**The same definition, recorded earlier.** `Equals()` compares everything. `ProjectionDefinition.IsSameAs()` passes over the components that one of the two was recorded without, as described [above](#files-written-by-an-earlier-version). Use `IsSameAs()` to decide whether a projection changed.

**The state of a tracked projection.** `StoredProjectionDefinition` holds the rules without any storage. It keeps the definition the documents were last fully built under (`Clean`), the one that ran last (`Current`) and the ones before it (`History`).

```cs
var evaluation = StoredProjectionDefinition.Evaluate(stored, running);

// FirstSeen, Unchanged, StillMixed, Changed or Superseded
var finding = evaluation.Finding;

// The row to write, or null when the stored row stands. With Unchanged, it is the same definition
// with the components that the stored one was recorded without: write it, and report nothing
var toStore = evaluation.ToStore;
```

- When the comparison answers `Unknown`, nothing says that the documents are a mix. `ToStore` then holds the running definition as the clean one. Report it once, and don't refuse the projection for it.
- After a change without a version bump the documents are a mix of two definitions (`IsMixed`). That stays so until a rebuild of the projection finishes or somebody accepts it, and the store then calls `Accept()`.
- `Superseded` means this node runs a definition that another node has already replaced. It is reported and nothing is refused.

**For a monitoring tool.** A store that records definitions answers `TracksProjectionDefinitions` with true, and its
databases implement `IEventDatabase.ReadRecordedProjectionDefinitionsAsync()`, without the members:
`FetchRecordedProjectionDefinitionsAsync()` fills them in with `RecordedProjectionDefinition.WithMembers()`. A store
that lets unchanged members of a composite keep their documents overrides `KeepsUnchangedMembersOf()`. For the rebuilds,
the databases implement `IEventDatabase.ReadUnfinishedRebuildsByIdentityAsync()`, one status for each shard that isn't
completed, by the rules of `RebuildByIdentityStatus.RollUp()`. A store built on `IEventStore<TOperations, TQuerySession>`
gets the identity source and the composite of each from its shards. Neither read may create or migrate anything.

**The daemon's steps.** Three members let a store act at the right moments. All have a default, so a store that doesn't track definitions implements none of them.

```cs
// On IEventStore<TOperations, TQuerySession>. Awaited when the daemon is about to start a shard,
// before it reads where the shard starts. Does nothing by default.
Task BeforeShardStartAsync(IEventDatabase database, ShardName name, ShardExecutionMode mode,
    CancellationToken token);

// On IEventStore<TOperations, TQuerySession>. Awaited once when a rebuild of a projection has
// finished on a database. Does nothing by default.
Task AfterProjectionRebuiltAsync(IEventDatabase database, string projectionName, string? tenantId,
    CancellationToken token);

// On IEventStore. What `projections definitions --accept` calls. Throws NotSupportedException by default.
Task AcceptProjectionDefinitionAsync(string projectionName, string? databaseIdentifier,
    CancellationToken token);
```

- `BeforeShardStartAsync` is where a store calls `StoredProjectionDefinition.Evaluate()`. An exception it throws fails the start of that one shard: the other shards start, and a start of the shard by name throws a `ShardStartException` with the store's exception inside. It runs after the checks that refuse a start outright, so a shard with an unfinished rebuild by identity never reaches it. It is called for every start of a shard that gets that far, a restart included. It isn't called for the replay of a projection rebuild, which `AfterProjectionRebuiltAsync` covers, and it isn't called when a subscription is rewound.
- To refuse a shard because its definition changed, throw a `ProjectionDefinitionChangedException` from `BeforeShardStartAsync`. It takes the shard's name and the comparison, or the text of `Describe()` with what your store adds to it. See [a refused shard](#a-refused-shard) for what callers see. Any other exception is reported as a fault.
- `AfterProjectionRebuiltAsync` is where a store calls `Accept()`. It is called for a rebuild by sequence, a rebuild by identity and a resumed one. It isn't called for a rebuild that failed, timed out, was cancelled or abandoned, or that found no events. `tenantId` is set when only one tenant was rebuilt. An exception it throws is logged as an error and doesn't fail the rebuild, which is done by then. The store's state is then as it was, and `--accept` records it by hand.
- `AcceptProjectionDefinitionAsync` does by hand what a finished rebuild does. `databaseIdentifier` is null for every database of the store.

### A refused shard

A shard that the store refuses stays stopped, and the other shards start. Asking for it by name throws a `ShardStartException`:

| | `Reason` | `InnerException` |
|---|---|---|
| The store refused a changed definition | `DefinitionChanged` | The store's `ProjectionDefinitionChangedException`, with `ProjectionName`, `Shard`, `Description` and `Comparison` |
| The step failed in any other way | `Faulted` | What the step threw |

`DefinitionChanged` isn't transient, so don't retry it in a loop. Rebuild the projection, give it a new version, or accept the definition. The daemon logs the refusal as a warning once for each description, and at Debug for every later attempt that finds the same one.

An assembly that ships projection base classes for others marks itself with `[assembly: ProjectionFrameworkAssembly]`, so that its own code is left out of every definition. JasperFx.Events, Marten, Polecat and Fisher are known by name.
