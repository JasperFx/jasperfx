using JasperFx.Core.Reflection;
using JasperFx.Events.Aggregation;
using JasperFx.Events.Projections;

namespace JasperFx.Events.InMemory;

/// <summary>
/// jasperfx#1420: rebuilding one tag value's document of a single-tag projection, the tag-keyed sibling of a
/// single-stream rebuild.
/// </summary>
public partial class InMemoryDocumentStore
{
    /// <summary>jasperfx#1420: this store rebuilds one tag value's document of a single-tag projection.</summary>
    public bool SupportsSingleTagRebuild => true;

    /// <summary>
    /// jasperfx#1420: rebuild the <typeparamref name="TDoc" /> document one DCB tag value keys, folding it from nothing
    /// over every event in the tenant that carries the tag value. The projection is the single-tag projection that
    /// produces <typeparamref name="TDoc" />: a <c>SingleTagProjection</c> class, or an
    /// <see cref="AggregateByTagAttribute" /> document registered with <c>Snapshot&lt;TDoc&gt;()</c>.
    /// </summary>
    /// <param name="tagValue">The tag (<c>new RoomNumber(101)</c>), the simple value it wraps (<c>101</c>), or the document's identity.</param>
    /// <param name="tenantId">The tenant whose document to rebuild. Null means the default tenant.</param>
    /// <param name="token"></param>
    /// <remarks>
    /// <para>
    /// The read and the write happen in one commit, so no other commit can land between them. An inline projection is
    /// folded over every committed event. An async one is folded only up to its shard's committed position, so the
    /// daemon does not apply the events after it a second time; to rebuild through a running daemon's next batch
    /// instead, call <see cref="IProjectionDaemon.RebuildIdentityAsync(string, string?, object, CancellationToken)" />
    /// with the document's identity.
    /// </para>
    /// <para>
    /// A tag value whose events fold to nothing, or to a delete, leaves no document.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentException">No single-tag projection produces <typeparamref name="TDoc" />.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The tag value is not of the projection's tag or identity type.</exception>
    public Task RebuildSingleTagAsync<TDoc>(object tagValue, string? tenantId = null, CancellationToken token = default)
        where TDoc : notnull
        => RebuildSingleTagAsync(typeof(TDoc), tagValue, tenantId, token);

    /// <inheritdoc cref="RebuildSingleTagAsync{TDoc}" />
    public async Task RebuildSingleTagAsync(Type documentType, object tagValue, string? tenantId,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(documentType);
        ArgumentNullException.ThrowIfNull(tagValue);

        var projection = singleTagProjectionFor(documentType);
        var tenant = tenantId ?? StorageConstants.DefaultTenantId;

        // Refuses a value of the wrong type before anything is read
        var identity = projection.ToIdentity(tagValue);

        var source = (ProjectionBase)projection;
        var shard = source.Lifecycle == ProjectionLifecycle.Async
            ? AllShards().First(x => x.Name.Name == source.Name).Name.Identity
            : null;

        await CommitAtomicallyAsync(async changes =>
        {
            // Inside the commit, so the reads below see exactly what the write is made against
            var ceiling = shard == null ? long.MaxValue : ProgressionFor(shard);

            var events = EventsForIdentity(
                new IdentityEventLoadRequest(IdentityEventSource.Tag, tenant, identity, 0, ceiling, int.MaxValue)
                {
                    TagType = projection.TagType,
                    EventTypes = source.IncludedEventTypes,
                    IncludeArchivedEvents = source.IncludeArchivedEvents,
                    IncludeTags = true
                });

            var session = ProjectionBatchSession(tenant);
            await ((ISingleTagProjection<IInMemoryDocumentSession>)projection)
                .RebuildIdentityAsync(session, tenant, tagValue, events, token).ConfigureAwait(false);

            foreach (var write in session.DrainProjectionWrites())
            {
                write(changes);
            }
        }, new InMemoryChangeSet(), token).ConfigureAwait(false);
    }

    private ISingleTagProjection singleTagProjectionFor(Type documentType)
    {
        var matches = Projections.All
            .Select(x => x is IProjectionWrapper wrapper ? wrapper.InnerProjection : x)
            .OfType<ISingleTagProjection>()
            .Where(x => x.DocumentType == documentType)
            .Distinct()
            .ToArray();

        return matches.Length switch
        {
            1 => matches[0],
            0 => throw new ArgumentException(
                $"No single-tag projection produces {documentType.FullNameInCode()}. Register a SingleTagProjection for it, "
                + "or mark it [AggregateByTag] and register it with Snapshot<T>().", nameof(documentType)),
            _ => throw new ArgumentException(
                $"Several single-tag projections produce {documentType.FullNameInCode()} "
                + $"({string.Join(", ", matches.Select(x => x.Name))}), so which one to rebuild is ambiguous.",
                nameof(documentType))
        };
    }
}
