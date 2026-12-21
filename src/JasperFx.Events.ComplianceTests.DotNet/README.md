# JasperFx.Events.ComplianceTests.DotNet

Shared compliance suites for the **.NET integrations** of Critter Stack stores: the ASP.NET Core streaming results,
EF Core projections and vector projections that Marten, Polecat and Fisher each ship (jasperfx#1475).

It is a separate package from `JasperFx.Events.ComplianceTests` on purpose. That package specifies store behaviour,
and the Kotlin/JVM port adopts it as its specification. The suites here cover .NET libraries the stores integrate
with: ASP.NET Core, EF Core and the shared vector types. Every store duplicated these tests, so they are shared,
but they are not part of the store specification.

Like `JasperFx.Events.ComplianceTests`, it ships **C# source, not a compiled assembly**, so the shared types compile
inside the consuming test project beside the store's own. It needs no global aliases. Each seam is a generic
parameter or an abstract fixture member. The package brings in EF Core (Relational) and the ASP.NET Core shared
framework, so any test project that references it compiles all three areas, whichever it enrols.

## Enrolling

Each area has a fixture to implement and one or more abstract suites to enrol, each with an empty subclass:

| Area | Fixture | Suites |
|---|---|---|
| ASP.NET Core streaming | `StreamingResultsComplianceFixture<TQuerySession>` | `StreamingResultsCompliance<TFixture, TQuerySession>` |
| EF Core projections | `EfCoreProjectionComplianceFixture` | `InlineEfCoreProjectionCompliance<TFixture>`, `AsyncEfCoreProjectionCompliance<TFixture>`, `LiveEfCoreAggregationCompliance<TFixture>` |
| Vector projections | `VectorProjectionComplianceFixture` | `VectorProjectionCompliance<TFixture>` |

```csharp
public class streaming_results_compliance
    : StreamingResultsCompliance<MartenStreamingFixture, IQuerySession>;
```

A suite creates a new fixture for every fact, so cache the store in a static field.

### ASP.NET Core streaming results

The fixture builds the store and wraps each of the store's result types in a one-line factory method, such as
`new StreamOne<T>(queryable) { EmitETag = emitETag }`. The suite executes each result against a `DefaultHttpContext`,
which is how all three stores' own tests already ran them, so no web host is involved. The store must:

- use Guid stream identities;
- register `ComplianceRevisionedIssue` as numerically revisioned, mapped to its `Version` member, because the
  ETag facts need a document that has a version;
- implement `ContinuationHeader`, which names its cursor header.

### EF Core projections

The suite owns the EF model: `ComplianceEfDbContext` with its four entities and tables. It also owns the projection
logic, in `ComplianceEfProjections`. A store writes three small projection classes over its own EF base classes,
each calling into that logic:

```csharp
public class ComplianceOrderProjection
    : EfCoreSingleStreamProjection<ComplianceEfOrder, Guid, ComplianceEfDbContext>
{
    public override ComplianceEfOrder? ApplyEvent(ComplianceEfOrder? snapshot, Guid identity, IEvent @event,
        ComplianceEfDbContext dbContext, IQuerySession session)
        => ComplianceEfProjections.ApplyOrder(snapshot, @event, dbContext);
}
```

`BuildStoreAsync(projection, lifecycle)` registers one of them and provisions its EF tables. `CreateDbContext()` hands
the suite a context on the store's database and schema, which it uses to read back what was written.

`ComplianceEfDbContext` counts how many contexts are created and disposed, and the SELECTs it runs against the orders
table. The disposal and batched-load facts rely on these counts, so they need nothing from the store. The counters
are static, so every EF Core suite runs in the `EfCoreComplianceCollection` with parallelization off.

### Vector projections

The store registers two vector projections over the fixture's `ComplianceEmbeddingProvider`, with maps declared by
`ComplianceVectorMaps.Articles` and `ComplianceVectorMaps.Memos`. Memos builds its text from an aggregate, so register
it async. Each projection class passes its `Configure` map straight through:

```csharp
public class ComplianceArticleVectors(IEmbeddingProvider provider)
    : VectorProjection<string>(ComplianceVectorMaps.ArticlesName, provider)
{
    protected override void Configure(VectorProjectionMap<string> map) => ComplianceVectorMaps.Articles(map);
}
```

A store whose projection writes documents, as Fisher's does, adds its own document interface to the
`ComplianceArticleEmbedding` and `ComplianceMemoEmbedding` partial classes. `ProjectAsync` appends the events and
returns once both projections have caught up. `LoadArticleAsync` and `LoadMemoAsync` read back what was stored, from a
table or a document.

## What stays in each store

The stores disagree on some behaviour rather than duplicating it, and that stays in each store's own tests:

- **ASP.NET Core:**
  - the total a page past the end reports;
  - what a malformed cursor does;
  - the ETag on a `Select` projection;
  - Marten's `WriteArray`/`WriteSingle` helpers and compiled-query results;
  - health-check registration, names and messages.
- **EF Core:**
  - retried-commit facts, because each store injects the failure its own way;
  - connection counting, which needs each database's own catalog;
  - schema placement of EF tables, where Marten and Polecat deliberately differ;
  - the conjoined-tenancy `ITenanted` refusal.
- **Vectors:**
  - where the vectors land: Marten's table DDL, Fisher's document and index checks;
  - which lifecycles a store refuses, and its message;
  - conjoined tenancy, which Marten runs inline and Fisher only through the daemon.

Vector *document search* is covered by `DocumentSearchCompliance` in `JasperFx.Events.ComplianceTests`.
