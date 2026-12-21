namespace JasperFx.Events.Aggregation;

/// <summary>
/// Marks an identity-less "boundary" aggregate — one with conventional
/// <c>Apply</c> / <c>Create</c> methods but no single-stream identity (no <c>Id</c>
/// property and no <see cref="AggregateIdentityAttribute"/>) — so the source
/// generator emits an evolver for it.
/// </summary>
/// <remarks>
/// Boundary aggregates span multiple streams by tag rather than being keyed to a
/// single stream id. They are fetched via the Dynamic Consistency Boundary (DCB)
/// surface — e.g. Marten's <c>FetchForWritingByTags&lt;T&gt;</c> /
/// <c>AggregateByTagsAsync&lt;T&gt;</c>, registered through
/// <c>RegisterTagType&lt;...&gt;().ForAggregate&lt;T&gt;()</c>.
///
/// Without a single-stream identity the generator cannot infer a <c>TId</c>, so by
/// default it emits nothing and the runtime throws
/// <c>InvalidProjectionException: No source-generated dispatcher found</c> when the
/// aggregate is fetched. Applying this attribute to the (partial) aggregate type
/// opts it into evolver generation: the generator emits an
/// <c>IGeneratedSyncEvolver&lt;TDoc, string&gt;</c> built from the type's
/// <c>Apply</c> / <c>Create</c> methods (the <c>string</c> TId is vestigial — it
/// matches the <c>SingleStreamProjection&lt;T, string&gt;</c> the DCB aggregator
/// builds and is never used by boundary-aggregate dispatch).
///
/// A boundary aggregate that also has its own identity — an <c>Id</c> member, typically left over
/// from an aggregate first written for a single stream — keeps the evolver keyed on that identity
/// for single-stream use, and gets the <c>string</c>-keyed evolver as well, because the DCB surface
/// fetches it as <c>&lt;T, string&gt;</c> whatever its <c>Id</c> says. See
/// <see href="https://github.com/JasperFx/jasperfx/issues/1184">#1184</see>.
///
/// The attribute must sit on the aggregate type in <b>its own defining assembly</b>:
/// that is the compilation the generator emits the
/// <see cref="GeneratedEvolverAttribute"/> into, and it is the assembly the runtime
/// scans (<c>typeof(TDoc).Assembly</c>) when resolving the evolver. See
/// <see href="https://github.com/JasperFx/jasperfx/issues/324">#324</see>.
///
/// <para>
/// Usually optional (<see href="https://github.com/JasperFx/jasperfx/issues/1454">#1454</see>): the generator
/// also treats a type as a boundary aggregate when the same compilation uses it as a DCB boundary model, as the
/// type of a Wolverine <c>[DcbModel]</c>, <c>[BoundaryModel]</c> or <c>[ReadDcbModel]</c> parameter, of an
/// <c>IEventBoundary&lt;T&gt;</c> parameter, or as the type argument of a
/// <c>FetchForWritingByTags&lt;T&gt;</c> / <c>AggregateByTagsAsync&lt;T&gt;</c> call. The attribute is still
/// needed when no such use is visible to the type's own compilation: when the boundary is fetched only by code
/// in another assembly (the generator warns there with JFXEVT022), or only through runtime code.
/// </para>
/// </remarks>
[AttributeUsage(AttributeTargets.Class)]
public class BoundaryAggregateAttribute : Attribute
{
}
