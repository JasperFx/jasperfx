using System;
using System.Linq;
using System.Threading.Tasks;
using Shouldly;
using Xunit;

namespace JasperFx.Events.ComplianceTests;

#region Stream identity guard events and aggregates

public record GuardLetterA;

public record GuardLetterB;

public record GuardLetterC;

/// <summary>A Guid-keyed aggregate with no projection registered, so its reads take the live plan.</summary>
public partial class GuardLetters
{
    public Guid Id { get; set; }
    public int Count { get; set; }

    public void Apply(GuardLetterA _) => Count++;
    public void Apply(GuardLetterB _) => Count++;
    public void Apply(GuardLetterC _) => Count++;
}

/// <summary>The string-keyed twin of <see cref="GuardLetters" />.</summary>
public partial class GuardKeyedLetters
{
    public string Id { get; set; } = string.Empty;
    public int Count { get; set; }

    public void Apply(GuardLetterA _) => Count++;
    public void Apply(GuardLetterB _) => Count++;
    public void Apply(GuardLetterC _) => Count++;
}

#endregion

/// <summary>
/// An empty stream identity — <see cref="Guid.Empty" />, or an empty or null stream key — names no stream, and is
/// never a wildcard (jasperfx#1472).
/// </summary>
/// <remarks>
/// <para>
/// Ported from Marten's <c>empty_stream_identity_is_not_a_wildcard</c> (marten#6283). Marten's stream read emitted
/// the stream predicate only for a non-empty id, so a read of <see cref="Guid.Empty" /> read every event of the
/// tenant, a live fold folded the whole store into one aggregate, and <c>CompactStreamAsync</c> rewrote another
/// stream's newest event as the compacted snapshot and deleted every other event, in one transaction. Every store
/// builds its stream reads its own way, so the guard is shared behaviour rather than shared code.
/// </para>
/// <para>
/// Writes are refused by the shared <c>EventOperationsBase</c> before they reach a store; the reads and compaction are
/// each store's own. Left behind: Marten's facts that seed a real <see cref="Guid.Empty" /> stream through its bulk
/// insert path (no shared surface can write one) and the batched string-key fetches, which
/// <see cref="IComplianceBatch" /> does not carry.
/// </para>
/// </remarks>
public abstract class StreamIdentityGuardCompliance<TFixture, TOperations, TQuerySession>
    : EventStoreComplianceSuite<TFixture, TOperations, TQuerySession>
    where TFixture : EventStoreComplianceFixture<TOperations, TQuerySession>, new()
    where TOperations : TQuerySession, IStorageOperations
{
    private static void addEventTypes(ComplianceStoreConfig config)
    {
        config.AddEventType<GuardLetterA>();
        config.AddEventType<GuardLetterB>();
        config.AddEventType<GuardLetterC>();
    }

    private static readonly Action<ComplianceStoreConfig> _configuration = config =>
    {
        config.SchemaName = "compliance_stream_identity_guard";
        addEventTypes(config);
    };

    private static readonly Action<ComplianceStoreConfig> _stringConfiguration = config =>
    {
        config.SchemaName = "compliance_stream_identity_guard_string";
        config.StreamIdentity = Events.StreamIdentity.AsString;
        addEventTypes(config);
    };

    protected override Action<ComplianceStoreConfig> Configuration => _configuration;

    private readonly Guid _first = Guid.NewGuid();
    private readonly Guid _second = Guid.NewGuid();
    private readonly string _firstKey = "first-" + Guid.NewGuid().ToString("N");
    private readonly string _secondKey = "second-" + Guid.NewGuid().ToString("N");

    private async Task seedTwoStreamsAsync()
    {
        await using var session = OpenSession();
        EventsFor(session).StartStream<GuardLetters>(_first, new GuardLetterA(), new GuardLetterB(), new GuardLetterA());
        EventsFor(session).StartStream<GuardLetters>(_second, new GuardLetterA(), new GuardLetterC());
        await SaveChangesAsync(session);
    }

    private async Task useStringIdentityAndSeedAsync()
    {
        await theFixture.ConfigureAsync(_stringConfiguration);
        await theFixture.CleanEventDataAsync();

        await using var session = OpenSession();
        EventsFor(session).StartStream<GuardKeyedLetters>(_firstKey, new GuardLetterA(), new GuardLetterB(),
            new GuardLetterA());
        EventsFor(session).StartStream<GuardKeyedLetters>(_secondKey, new GuardLetterA(), new GuardLetterC());
        await SaveChangesAsync(session);
    }

    // ---- Guid.Empty ----

    // Marten: empty_stream_identity_is_not_a_wildcard.fetching_the_empty_guid_reads_nothing_when_there_is_no_such_stream
    [Fact]
    public async Task fetching_the_empty_guid_reads_nothing()
    {
        await seedTwoStreamsAsync();

        await using var query = OpenSession();
        (await EventsFor(query).FetchStreamAsync(Guid.Empty, token: Cancellation)).ShouldBeEmpty();
    }

    // Marten: empty_stream_identity_is_not_a_wildcard.aggregating_the_empty_guid_does_not_fold_the_whole_store
    [Fact]
    public async Task aggregating_the_empty_guid_does_not_fold_the_whole_store()
    {
        await seedTwoStreamsAsync();

        await using var query = OpenSession();
        (await EventsFor(query).AggregateStreamAsync<GuardLetters>(Guid.Empty, token: Cancellation)).ShouldBeNull();
    }

    // Marten: empty_stream_identity_is_not_a_wildcard.fetching_the_latest_of_the_empty_guid_does_not_fold_the_whole_store
    [Fact]
    public async Task fetching_the_latest_of_the_empty_guid_does_not_fold_the_whole_store()
    {
        await seedTwoStreamsAsync();

        await using var session = OpenSession();
        (await EventsFor(session).FetchLatest<GuardLetters>(Guid.Empty, Cancellation)).ShouldBeNull();
    }

    // Marten: empty_stream_identity_is_not_a_wildcard.compacting_the_empty_guid_is_refused
    [Fact]
    public async Task compacting_the_empty_guid_is_refused()
    {
        await seedTwoStreamsAsync();

        await using var session = OpenSession();
        var ex = await Should.ThrowAsync<ArgumentOutOfRangeException>(
            () => EventsFor(session).CompactStreamAsync<GuardLetters>(Guid.Empty));
        ex.ParamName.ShouldBe("streamId");
    }

    // Marten: empty_stream_identity_is_not_a_wildcard.compacting_the_empty_guid_leaves_every_other_stream_alone
    [Fact]
    public async Task compacting_the_empty_guid_leaves_every_other_stream_alone()
    {
        await seedTwoStreamsAsync();

        await using (var session = OpenSession())
        {
            try
            {
                await EventsFor(session).CompactStreamAsync<GuardLetters>(Guid.Empty);
                await SaveChangesAsync(session);
            }
            catch (ArgumentOutOfRangeException)
            {
                // The refusal; what matters here is what is left afterwards
            }
        }

        await using var query = OpenSession();

        var first = await EventsFor(query).FetchStreamAsync(_first, token: Cancellation);
        first.Select(x => x.Data.GetType())
            .ShouldBe(new[] { typeof(GuardLetterA), typeof(GuardLetterB), typeof(GuardLetterA) });

        var second = await EventsFor(query).FetchStreamAsync(_second, token: Cancellation);
        second.Select(x => x.Data.GetType()).ShouldBe(new[] { typeof(GuardLetterA), typeof(GuardLetterC) });
    }

    // Marten: the remark on empty_stream_identity_is_not_a_wildcard -- "Marten refuses both values on Append and
    // StartStream", which the shared EventOperationsBase now does for every store.
    [Fact]
    public async Task the_empty_guid_cannot_be_started_or_appended_to()
    {
        await using var session = OpenSession();

        Should.Throw<ArgumentOutOfRangeException>(() =>
            EventsFor(session).StartStream(Guid.Empty, new GuardLetterA()));
        Should.Throw<ArgumentOutOfRangeException>(() =>
            EventsFor(session).StartStream<GuardLetters>(Guid.Empty, new GuardLetterA()));
        Should.Throw<ArgumentOutOfRangeException>(() =>
            EventsFor(session).Append(Guid.Empty, new GuardLetterA()));
    }

    // ---- "" and null stream keys ----

    // Marten: empty_stream_identity_is_not_a_wildcard.fetching_an_empty_or_null_key_reads_nothing
    [Theory]
    [InlineData("")]
    [InlineData(null)]
    public async Task fetching_an_empty_or_null_key_reads_nothing(string? streamKey)
    {
        await useStringIdentityAndSeedAsync();

        await using var query = OpenSession();
        (await EventsFor(query).FetchStreamAsync(streamKey!, token: Cancellation)).ShouldBeEmpty();
    }

    // Marten: empty_stream_identity_is_not_a_wildcard.aggregating_an_empty_or_null_key_does_not_fold_the_whole_store
    [Theory]
    [InlineData("")]
    [InlineData(null)]
    public async Task aggregating_an_empty_or_null_key_does_not_fold_the_whole_store(string? streamKey)
    {
        await useStringIdentityAndSeedAsync();

        await using var query = OpenSession();
        (await EventsFor(query).AggregateStreamAsync<GuardKeyedLetters>(streamKey!, token: Cancellation))
            .ShouldBeNull();
    }

    // Marten: empty_stream_identity_is_not_a_wildcard
    //   .fetching_the_latest_of_an_empty_or_null_key_does_not_fold_the_whole_store
    [Theory]
    [InlineData("")]
    [InlineData(null)]
    public async Task fetching_the_latest_of_an_empty_or_null_key_does_not_fold_the_whole_store(string? streamKey)
    {
        await useStringIdentityAndSeedAsync();

        await using var session = OpenSession();
        (await EventsFor(session).FetchLatest<GuardKeyedLetters>(streamKey!, Cancellation)).ShouldBeNull();
    }

    // Marten: empty_stream_identity_is_not_a_wildcard.fetching_an_empty_or_null_key_for_writing_is_refused
    [Theory]
    [InlineData("")]
    [InlineData(null)]
    public async Task fetching_an_empty_or_null_key_for_writing_is_refused(string? streamKey)
    {
        await useStringIdentityAndSeedAsync();

        await using var session = OpenSession();
        await Should.ThrowAsync<ArgumentOutOfRangeException>(
            () => EventsFor(session).FetchForWriting<GuardKeyedLetters>(streamKey!, Cancellation));
    }

    // Marten: empty_stream_identity_is_not_a_wildcard
    //   .compacting_an_empty_or_null_key_is_refused_and_leaves_every_stream_alone
    [Theory]
    [InlineData("")]
    [InlineData(null)]
    public async Task compacting_an_empty_or_null_key_is_refused_and_leaves_every_stream_alone(string? streamKey)
    {
        await useStringIdentityAndSeedAsync();

        ArgumentOutOfRangeException? refusal = null;
        await using (var session = OpenSession())
        {
            try
            {
                await EventsFor(session).CompactStreamAsync<GuardKeyedLetters>(streamKey!);
                await SaveChangesAsync(session);
            }
            catch (ArgumentOutOfRangeException e)
            {
                refusal = e;
            }
        }

        // What is left first, so that a regression reads as the data loss it is
        await using var query = OpenSession();
        (await EventsFor(query).FetchStreamAsync(_firstKey, token: Cancellation)).Count.ShouldBe(3);
        (await EventsFor(query).FetchStreamAsync(_secondKey, token: Cancellation)).Count.ShouldBe(2);

        refusal.ShouldNotBeNull().ParamName.ShouldBe("streamKey");
    }

    // The string twin of the_empty_guid_cannot_be_started_or_appended_to
    [Theory]
    [InlineData("")]
    [InlineData(null)]
    public async Task an_empty_or_null_key_cannot_be_started_or_appended_to(string? streamKey)
    {
        await theFixture.ConfigureAsync(_stringConfiguration);

        await using var session = OpenSession();

        Should.Throw<ArgumentOutOfRangeException>(() =>
            EventsFor(session).StartStream(streamKey!, new GuardLetterA()));
        Should.Throw<ArgumentOutOfRangeException>(() =>
            EventsFor(session).Append(streamKey!, new GuardLetterA()));
    }
}
