# JasperFx.DynamicLinq

Dynamic LINQ for the Critter Stack, built on [System.Linq.Dynamic.Core](https://dynamic-linq.net/):

- `JasperFx.Linq.DynamicQuery` composes a predicate and an ordering written as text onto a store's own
  `IQueryable`, under a `DynamicQueryPolicy`.
- `DocumentQueryOptions.ApplyCriteriaTo(...)` applies the document diagnostics `Where` / `OrderBy` criteria
  the same way, and reports a refusal as a `DocumentCriteriaNotSupportedException`.
- The `stream-query` command, which queries the streams of the application's event store.

It is a separate package so that applications that reference only `JasperFx` and `JasperFx.Events`, Native AOT
applications especially, do not carry System.Linq.Dynamic.Core (jasperfx#1417). Its public surface is annotated
`[RequiresDynamicCode]` / `[RequiresUnreferencedCode]`, and text criteria are refused in a Native AOT process.

The contract types (`DynamicQueryText`, `DynamicQueryPolicy`, `DynamicQueryShapeRules`, `DynamicQueryException`,
and `DocumentQueryCriteria.IsTranslationFailure` / `Untranslatable` / `IsAvailable`) stay in the core `JasperFx`
package, in the same namespaces, so code that only declares a policy or handles a refusal does not need this one.
