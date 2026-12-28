using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Events.Tags;

namespace JasperFx.Events.ComplianceTests;

/// <summary>
/// The batched query surface, which has no JasperFx abstraction today: Marten exposes it through an
/// <c>IBatchEvents</c> sub-object (<c>batch.Events.EventsExist(query)</c>), Polecat and Fisher partly flat on
/// their own batch type. Method names and signatures already match exactly; only the accessor path differs.
/// </summary>
/// <remarks>
/// <para>
/// As with the products' own batched queries, the tasks returned here do not complete until
/// <see cref="Execute"/> has run.
/// </para>
/// <para>
/// The aggregate fetches, by <c>Guid</c> and by <c>string</c> key (jasperfx#1466), are default members that throw, so a store's adapter keeps
/// compiling against a newer compliance package. A store that implements them sets
/// <see cref="EventStoreComplianceFixture{TOperations,TQuerySession}.SupportsBatchedAggregateFetching" />,
/// and until it does the batched rows of the fetch suites skip.
/// </para>
/// <para>
/// The document load (marten#6412) is a default member that throws for the same reason, gated by
/// <see cref="EventStoreComplianceFixture{TOperations,TQuerySession}.SupportsBatchedDocumentLoads" />.
/// </para>
/// </remarks>
public interface IComplianceBatch
{
    Task<bool> EventsExist(EventTagQuery query);

    Task<IEventBoundary<T>> FetchForWritingByTags<T>(EventTagQuery query) where T : class;

    /// <summary>The batched <c>FetchForWriting&lt;T&gt;(Guid)</c>. The batch has to come from a writable session.</summary>
    Task<IEventStream<T>> FetchForWriting<T>(Guid id) where T : class => throw notImplemented();

    /// <summary>The batched <c>FetchForWriting&lt;T&gt;(Guid, long)</c>.</summary>
    Task<IEventStream<T>> FetchForWriting<T>(Guid id, long expectedVersion) where T : class
        => throw notImplemented();

    /// <summary>The batched <c>FetchForExclusiveWriting&lt;T&gt;(Guid)</c>.</summary>
    Task<IEventStream<T>> FetchForExclusiveWriting<T>(Guid id) where T : class => throw notImplemented();

    /// <summary>The batched <c>FetchLatest&lt;T&gt;(Guid)</c>.</summary>
    Task<T?> FetchLatest<T>(Guid id) where T : class => throw notImplemented();

    /// <summary>
    /// The batched <c>QueryByTags</c> (jasperfx#1472). A batch from a query session is enough. Gated by
    /// <see cref="EventStoreComplianceFixture{TOperations,TQuerySession}.SupportsBatchedTagQueries" />.
    /// </summary>
    Task<IReadOnlyList<IEvent>> QueryByTags(EventTagQuery query) => throw tagReadsNotImplemented();

    /// <summary>
    /// The batched <c>AggregateByTags&lt;T&gt;</c> (jasperfx#1472). A read, never a boundary: it adds no consistency
    /// check to a save.
    /// </summary>
    Task<T?> AggregateByTags<T>(EventTagQuery query) where T : class => throw tagReadsNotImplemented();

    /// <summary>
    /// The batched document load, <c>batch.Load&lt;T&gt;(id)</c> (marten#6412), so one batch can read a document
    /// beside its event reads. A batch from a query session is enough. Ids are a <see cref="Guid" /> or a
    /// <see cref="string" /> (the facts use <see cref="Guid" />), forwarded to the store's own overload:
    /// </summary>
    /// <remarks>
    /// <code>
    /// public Task&lt;T?&gt; Load&lt;T&gt;(object id) where T : class =&gt; id switch
    /// {
    ///     Guid guid =&gt; _batch.Load&lt;T&gt;(guid),
    ///     string text =&gt; _batch.Load&lt;T&gt;(text),
    ///     _ =&gt; throw new ArgumentOutOfRangeException(nameof(id))
    /// };
    /// </code>
    /// Gated by <see cref="EventStoreComplianceFixture{TOperations,TQuerySession}.SupportsBatchedDocumentLoads" />.
    /// </remarks>
    Task<T?> Load<T>(object id) where T : class => throw documentLoadsNotImplemented();

    /// <summary>The batched <c>FetchForWriting&lt;T&gt;(string)</c>, on a string-keyed store.</summary>
    Task<IEventStream<T>> FetchForWriting<T>(string key) where T : class => throw notImplemented();

    /// <summary>The batched <c>FetchForWriting&lt;T&gt;(string, long)</c>.</summary>
    Task<IEventStream<T>> FetchForWriting<T>(string key, long expectedVersion) where T : class
        => throw notImplemented();

    /// <summary>The batched <c>FetchForExclusiveWriting&lt;T&gt;(string)</c>.</summary>
    Task<IEventStream<T>> FetchForExclusiveWriting<T>(string key) where T : class => throw notImplemented();

    /// <summary>The batched <c>FetchLatest&lt;T&gt;(string)</c>.</summary>
    Task<T?> FetchLatest<T>(string key) where T : class => throw notImplemented();

    Task Execute(CancellationToken token = default);

    private static NotSupportedException tagReadsNotImplemented()
        => new("This compliance batch adapter does not implement the batched tag reads. Implement QueryByTags and AggregateByTags and set SupportsBatchedTagQueries on the fixture.");

    private static NotSupportedException documentLoadsNotImplemented()
        => new("This compliance batch adapter does not implement the batched document load. Implement Load and set SupportsBatchedDocumentLoads on the fixture.");

    private static NotSupportedException notImplemented()
        => new("This compliance batch adapter does not implement the batched aggregate fetches. Implement them and set SupportsBatchedAggregateFetching on the fixture.");
}
