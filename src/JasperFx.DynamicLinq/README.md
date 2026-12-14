# JasperFx.DynamicLinq

The Dynamic LINQ engine for the Critter Stack, built on [System.Linq.Dynamic.Core](https://dynamic-linq.net/).

Deploy this package with an application to enable text predicates and orderings:
- `JasperFx.Linq.DynamicQuery`
- document diagnostics criteria (`DocumentQueryOptions.ApplyCriteriaTo`, which CritterWatch's document explorer uses)
- the `stream-query` command's `--where` / `--order-by` flags

Nothing needs to reference it or register it. JasperFx defines the `IDynamicQueryEngine` hook. On first use,
`DynamicQuery` loads this package by name and creates the engine its `[assembly: DynamicQueryEngine]` attribute
names. Without it, `DynamicQuery.IsAvailable` is false and criteria are refused by name, never ignored.

It is a separate package so that System.Linq.Dynamic.Core never reaches an application that does not ask for it,
Native AOT applications above all (jasperfx#1417). Marten, Polecat, Fisher and Wolverine do not reference it. A
Native AOT process never loads it.
