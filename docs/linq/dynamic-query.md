# Dynamic LINQ Queries

`JasperFx.Linq.DynamicQuery` turns a predicate and an ordering written as **text** into a composed
`IQueryable` over an element type known only at runtime. The store's own LINQ provider then does the
translation, so member casing, enum storage, soft deletes, tenancy, hierarchies and duplicated-field
indexes stay the store's job. It is how the document diagnostics surface (`DocumentQueryOptions.Where` /
`OrderBy`) and the `stream-query` command's `--where` / `--order-by` flags work. It is built on
[System.Linq.Dynamic.Core](https://dynamic-linq.net/).

## The engine package

`DynamicQuery` is in core `JasperFx`, but the engine that does the work is not. It is the **`JasperFx.DynamicLinq`**
package (jasperfx#1417), the only package that depends on System.Linq.Dynamic.Core. Applications that don't deploy it,
Native AOT applications above all, don't carry the library. Marten, Polecat, Fisher and Wolverine call
`DynamicQuery` and `DocumentQueryOptions.ApplyCriteriaTo` without referencing the package. Whatever needs text
criteria deploys it, which in practice means the CritterWatch agent:

```shell
dotnet add package JasperFx.DynamicLinq
```

There is nothing to register. On first use, `DynamicQuery` loads the package by name and creates the engine named
by its `[assembly: DynamicQueryEngine]` attribute. Without the package, `DynamicQuery.IsAvailable` and
`DocumentQueryCriteria.IsAvailable` are false. `ApplyCriteriaTo` then refuses criteria with a
`DocumentCriteriaNotSupportedException`, `DynamicQuery.Apply` throws a `NotSupportedException`, and `stream-query`
refuses `--where` / `--order-by`. All three name the package. Nothing happens at startup either way. A Native AOT
process never looks for the package, and criteria are always unavailable there.
`DynamicQuery.RegisterEngine(IDynamicQueryEngine)` sets an engine explicitly.

```cs
IQueryable<Order> orders = session.Query<Order>();

var filtered = DynamicQuery.Apply(orders,
    new DynamicQueryText("Status = \"Open\" and Total > @0", "PlacedAt desc", [100m]));

// Still unexecuted — run it with the store's own async terminators.
var page = await filtered.Take(25).ToListAsync();
```

The non-generic overload takes an `IQueryable` whose element type is known only as a `System.Type`, and
`DynamicQuery.Validate(Type, DynamicQueryText)` checks text against a type without a source.

## The dialect

C#-flavoured, not SQL:

| Want | Write |
|---|---|
| equality | `Status = "Open"` or `Status == "Open"` |
| inequality | `Quantity != 5` or `Quantity <> 5` |
| logic | `and` / `or` / `not` (case-insensitive: `AND` works too) |
| null | `Notes = null`, `Notes != null` |
| text | `Name.StartsWith("Ac")`, `Name.Contains("tech")`, `Name.EndsWith("x")` |
| a set | `Status in @0` with an array argument, or `Name in ("a", "b")` |
| nested | `ShipTo.City = "Austin"` |
| collections | `Tags.Contains("vip")`, `Items.Any(Quantity > 5)` |
| ordering | `PlacedAt desc, Id` |

Member names are matched **case-insensitively** against the C# type, never against the JSON. An enum
member compares against its name as a string (`Status = "Shipped"`).

### Prefer typed `@n` arguments to literals

`Total > @0` with a `decimal` argument has no number-format or time-zone question to answer. When text
must stand in for a value, date text is read as **UTC** unless it carries its own offset, and numbers are
read with the invariant culture. Arguments that crossed a wire as JSON (`JsonElement`) are unwrapped to
strings, numbers, booleans and typed arrays, and a string is converted to a `Guid`, `DateTime` or
`DateTimeOffset` when it is compared with one.

## Locked down twice

The parser runs with no custom types, no `new`, and no type lookup by name, so `System.IO.File`,
`Process`, `Activator`, `typeof` and `GetType()` are unreachable. That is not enough on its own: Dynamic
LINQ's predefined types (`Math`, `Convert`, `DateTime.UtcNow`, every `string` instance method) stay
reachable, and a LINQ provider evaluates any subtree that does not touch the document **in process**, so
`Name = "x".PadLeft(2000000000)` would run on the server.

Every parsed clause is therefore checked against an allow-list before a provider sees it:

- only the string methods `StartsWith`, `EndsWith`, `Contains`, `ToLower`, `ToUpper`, `Trim`,
  `IsNullOrEmpty`, `IsNullOrWhiteSpace` and comparisons, plus collection `Any`, `All`, `Contains` and
  `Count` — and each call must touch the document;
- no static members, no conditionals (`iif`, `np()`), no construction beyond dates, times and Guids;
- caps on the text length (2,000), the number of arguments (64) and the parsed tree (500 nodes).

A refusal or a parse failure throws `DynamicQueryException`, which carries the `Clause`, the `Reason`
written for the person who typed the text, and — for a parse failure — the `Position` it stopped at.

## Store shape rules

Most shapes a provider cannot translate fail honestly when the query runs. A few translate into SQL that
runs and returns the **wrong rows**. A store refuses those up front with a `DynamicQueryPolicy`:

```cs
var policy = DynamicQueryPolicy.Default.WithRules(
    DynamicQueryShapeRules.NoMemberAccessOn<DateTimeOffset>("compare the whole date with an @n argument."),
    DynamicQueryShapeRules.NoCollectionSizeProperty("use Any() instead of Count."));
```

### SQL null semantics

Every SQL-backed store compares with three-valued logic: `NULL <> 'x'` is *unknown*, so
`Notes != "fragile"` leaves out every row whose `Notes` is null, where the same text read as C# keeps them.
Measured on Marten, Polecat and Fisher alike. `DynamicQueryShapeRules.SqlNullSemantics()` refuses `<>`, or
`not` over a comparison or string method, on a member that can be null (by `Nullable<T>` or nullable reference
annotations; an unannotated reference counts as nullable) unless the text settles the null case itself:

```text
Notes != "fragile" or Notes = null        -- keeps the rows with no notes
Notes != null and Notes != "fragile"      -- drops them
```

Every SQL-backed store should add it; an in-memory store has no reason to.

## Document diagnostics

Stores apply `DocumentQueryOptions.Where` / `OrderBy` with `ApplyCriteriaTo`, which maps every failure
onto the contract's `DocumentCriteriaNotSupportedException` (with `Position` for a parse failure):

```cs
var queryable = options.ApplyCriteriaTo(session.Query<T>(), tieBreaker: "Id", policy: storePolicy);
try
{
    total = await queryable.CountAsync(token);
}
catch (Exception e) when (DocumentQueryCriteria.IsTranslationFailure(e))
{
    throw options.Untranslatable(e);
}
```

A store that cannot apply criteria at all still throws the refusal — never the unfiltered page.

## Native AOT

Not supported, and annotated `[RequiresDynamicCode]` / `[RequiresUnreferencedCode]`: applying text to a
runtime type closes generic `Queryable` operators at runtime. `DocumentQueryCriteria.IsAvailable` is false
under AOT, and `ApplyCriteriaTo` refuses rather than tries.
