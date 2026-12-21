using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace JasperFx.Events.ComplianceTests;

/// <summary>
/// The event store operations by a stream identity held as <see cref="object"/>, a <see cref="Guid"/> or a
/// <see cref="string"/>, for suites that run one set of facts under both <see cref="StreamIdentity"/> values
/// (jasperfx#1466's string-identity cell). Each method calls the store's own <c>Guid</c> or <c>string</c>
/// overload, never a generic one, so the path under test is the one a caller with a plain key takes.
/// </summary>
/// <remarks>
/// These are named static methods, not extension methods named like the operations they forward to, on
/// purpose: <c>StartStream&lt;T&gt;(params object[] events)</c> would quietly take an <see cref="object"/>
/// key as the stream's first event.
/// </remarks>
internal static class ComplianceStreams
{
    /// <summary>
    /// A new stream identity. A string key carries a slash and a dash, as
    /// <see cref="StringStreamIdentityCompliance{TFixture,TOperations,TQuerySession}"/>'s do: legal in a key,
    /// and the first thing to break where a key is ever interpolated into SQL.
    /// </summary>
    public static object NewKey(StreamIdentity identity, string prefix)
        => identity == StreamIdentity.AsString ? $"{prefix}/{Guid.NewGuid():N}-01" : Guid.NewGuid();

    /// <summary>The identity a write handle carries: its <c>Id</c>, or its <c>Key</c> on a string-keyed store.</summary>
    public static object IdentityOf<T>(IEventStream<T> stream, StreamIdentity identity) where T : class
        => identity == StreamIdentity.AsString ? stream.Key! : stream.Id;

    public static StreamAction StartStream<T>(IEventStoreOperations events, object key, IEnumerable<object> data)
        where T : class
        => key switch
        {
            Guid id => events.StartStream<T>(id, data),
            string k => events.StartStream<T>(k, data),
            _ => throw unsupported(key)
        };

    public static StreamAction Append(IEventStoreOperations events, object key, params object[] data)
        => key switch
        {
            Guid id => events.Append(id, data),
            string k => events.Append(k, data),
            _ => throw unsupported(key)
        };

    public static StreamAction Append(IEventStoreOperations events, object key, long expectedVersion,
        params object[] data)
        => key switch
        {
            Guid id => events.Append(id, expectedVersion, data),
            string k => events.Append(k, expectedVersion, data),
            _ => throw unsupported(key)
        };

    public static Task<IEventStream<T>> FetchForWriting<T>(IEventStoreOperations events, object key,
        CancellationToken token) where T : class
        => key switch
        {
            Guid id => events.FetchForWriting<T>(id, token),
            string k => events.FetchForWriting<T>(k, token),
            _ => throw unsupported(key)
        };

    public static Task<IEventStream<T>> FetchForWriting<T>(IEventStoreOperations events, object key,
        long expectedVersion, CancellationToken token) where T : class
        => key switch
        {
            Guid id => events.FetchForWriting<T>(id, expectedVersion, token),
            string k => events.FetchForWriting<T>(k, expectedVersion, token),
            _ => throw unsupported(key)
        };

    public static Task<IEventStream<T>> FetchForExclusiveWriting<T>(IEventStoreOperations events, object key,
        CancellationToken token) where T : class
        => key switch
        {
            Guid id => events.FetchForExclusiveWriting<T>(id, token),
            string k => events.FetchForExclusiveWriting<T>(k, token),
            _ => throw unsupported(key)
        };

    public static async Task<IReadOnlyList<IEventStream<T>>> FetchManyForWriting<T>(IEventStoreOperations events,
        IReadOnlyList<object> keys, StreamIdentity identity, CancellationToken token) where T : class
        => identity == StreamIdentity.AsString
            ? await events.FetchManyForWriting<T>(keys.Cast<string>().ToArray(), token).ConfigureAwait(false)
            : await events.FetchManyForWriting<T>(keys.Cast<Guid>().ToArray(), token).ConfigureAwait(false);

    public static ValueTask<T?> FetchLatest<T>(IEventStoreOperations events, object key, CancellationToken token)
        where T : class
        => key switch
        {
            Guid id => events.FetchLatest<T>(id, token),
            string k => events.FetchLatest<T>(k, token),
            _ => throw unsupported(key)
        };

    public static ValueTask<T?> ProjectLatest<T>(IEventStoreOperations events, object key, CancellationToken token)
        where T : class
        => key switch
        {
            Guid id => events.ProjectLatest<T>(id, token),
            string k => events.ProjectLatest<T>(k, token),
            _ => throw unsupported(key)
        };

    public static Task<T?> AggregateStream<T>(IEventStoreOperations events, object key, CancellationToken token)
        where T : class
        => key switch
        {
            Guid id => events.AggregateStreamAsync<T>(id, token: token),
            string k => events.AggregateStreamAsync<T>(k, token: token),
            _ => throw unsupported(key)
        };

    public static Task<StreamState?> FetchStreamState(IEventStoreOperations events, object key,
        CancellationToken token)
        => key switch
        {
            Guid id => events.FetchStreamStateAsync(id, token),
            string k => events.FetchStreamStateAsync(k, token),
            _ => throw unsupported(key)
        };

    public static Task WriteToAggregate<T>(IEventStoreOperations events, object key,
        Action<IEventStream<T>> writing, CancellationToken token) where T : class
        => key switch
        {
            Guid id => events.WriteToAggregate(id, writing, token),
            string k => events.WriteToAggregate(k, writing, token),
            _ => throw unsupported(key)
        };

    public static Task WriteToAggregate<T>(IEventStoreOperations events, object key,
        Func<IEventStream<T>, Task> writing, CancellationToken token) where T : class
        => key switch
        {
            Guid id => events.WriteToAggregate(id, writing, token),
            string k => events.WriteToAggregate(k, writing, token),
            _ => throw unsupported(key)
        };

    public static Task WriteToAggregate<T>(IEventStoreOperations events, object key, int expectedVersion,
        Action<IEventStream<T>> writing, CancellationToken token) where T : class
        => key switch
        {
            Guid id => events.WriteToAggregate(id, expectedVersion, writing, token),
            string k => events.WriteToAggregate(k, expectedVersion, writing, token),
            _ => throw unsupported(key)
        };

    public static Task AppendOptimistic(IEventStoreOperations events, object key, CancellationToken token,
        params object[] data)
        => key switch
        {
            Guid id => events.AppendOptimistic(id, token, data),
            string k => events.AppendOptimistic(k, token, data),
            _ => throw unsupported(key)
        };

    public static Task AppendExclusive(IEventStoreOperations events, object key, CancellationToken token,
        params object[] data)
        => key switch
        {
            Guid id => events.AppendExclusive(id, token, data),
            string k => events.AppendExclusive(k, token, data),
            _ => throw unsupported(key)
        };

    /// <summary><see cref="IComplianceBatch.FetchLatest{T}(Guid)"/> or its string-keyed twin, for a batch with several items.</summary>
    public static Task<T?> FetchLatest<T>(IComplianceBatch batch, object key) where T : class
        => key switch
        {
            Guid id => batch.FetchLatest<T>(id),
            string k => batch.FetchLatest<T>(k),
            _ => throw unsupported(key)
        };

    private static ArgumentException unsupported(object key)
        => new($"A stream identity is a Guid or a string, not {key.GetType().FullName}.", nameof(key));
}
