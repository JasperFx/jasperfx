using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Descriptors;
using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.Descriptors;
using JasperFx.Events.Projections;
using Microsoft.Extensions.Logging;
using Shouldly;
using Xunit;

namespace EventTests;

/// <summary>
/// jasperfx#1322: the store-agnostic single-stream rebuild ships as default interface members, so a store built
/// against an older JasperFx still loads. The defaults throw, naming the store, and the capability flag says no.
/// </summary>
public class SingleStreamRebuildDefaultsTests
{
    private sealed class BareEventStore : IEventStore
    {
        public Task<EventStoreUsage?> TryCreateUsage(CancellationToken token) => throw new NotImplementedException();
        public Uri Subject => throw new NotImplementedException();

        public ValueTask<IProjectionDaemon> BuildProjectionDaemonAsync(
            string? tenantIdOrDatabaseIdentifier = null, ILogger? logger = null)
            => throw new NotImplementedException();

        public ValueTask<IProjectionDaemon> BuildProjectionDaemonAsync(DatabaseId id)
            => throw new NotImplementedException();

        public Meter Meter => throw new NotImplementedException();
        public ActivitySource ActivitySource => throw new NotImplementedException();
        public string MetricsPrefix => throw new NotImplementedException();
        public DatabaseCardinality DatabaseCardinality => throw new NotImplementedException();
        public bool HasMultipleTenants => throw new NotImplementedException();
        public EventStoreIdentity Identity => throw new NotImplementedException();
        public IReadOnlyEventStore OpenReadOnlyEventStore() => throw new NotImplementedException();

        public Task CompactStreamAsync(Guid streamId, CancellationToken token = default)
            => throw new NotImplementedException();

        public Task CompactStreamAsync(string streamKey, CancellationToken token = default)
            => throw new NotImplementedException();
    }


    [Fact]
    public void a_store_that_predates_it_says_it_cannot_rebuild_a_single_stream()
        => ((IEventStore)new BareEventStore()).SupportsSingleStreamRebuild.ShouldBeFalse();

    [Fact]
    public async Task the_document_type_overload_throws_naming_the_store()
    {
        IEventStore store = new BareEventStore();

        var ex = await Should.ThrowAsync<NotSupportedException>(() =>
            store.RebuildSingleStreamAsync(typeof(string), Guid.NewGuid(), null, CancellationToken.None));

        ex.Message.ShouldContain("jasperfx#1322");
        ex.Message.ShouldContain(nameof(BareEventStore));
    }

    [Fact]
    public async Task the_projection_name_overload_throws_naming_the_store()
    {
        IEventStore store = new BareEventStore();

        var ex = await Should.ThrowAsync<NotSupportedException>(() =>
            store.RebuildSingleStreamAsync("Trips", Guid.NewGuid(), "acme", CancellationToken.None));

        ex.Message.ShouldContain("jasperfx#1322");
        ex.Message.ShouldContain(nameof(BareEventStore));
    }
}
