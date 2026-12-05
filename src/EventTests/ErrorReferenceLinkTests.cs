using JasperFx;
using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using JasperFx.Events.Tags;
using JasperFx.MultiTenancy;
using Shouldly;

namespace EventTests;

/// <summary>
///     jasperfx#1341: the exceptions the Critter Stack AI Skills cover link to their page in the JasperFx error
///     reference, through <see cref="Exception.HelpLink" /> and through the last line of the message.
/// </summary>
public class ErrorReferenceLinkTests
{
    public static TheoryData<string, Exception> Linked => new()
    {
        { "concurrency-exception", new ConcurrencyException("stale") },
        { "stream-locked-exception", new StreamLockedException(13, null) },
        { "stream-locked-exception", new StreamLockedException(["ledger/1", "ledger/2"], null) },
        { "event-stream-unexpected-max-event-id-exception", new EventStreamUnexpectedMaxEventIdException(13, typeof(AEvent), 2, 3) },
        { "event-stream-unexpected-max-event-id-exception", new EventStreamUnexpectedMaxEventIdException("moved") },
        { "dcb-concurrency-exception", new DcbConcurrencyException(new EventTagQuery().Or(Guid.NewGuid()), 42) },
        { "existing-stream-id-collision-exception", new ExistingStreamIdCollisionException("stream-1", typeof(AEvent)) },
        { "non-existent-stream-exception", new NonExistentStreamException(Guid.NewGuid()) },
        { "archived-stream-exception", new ArchivedStreamException("ledger/1") },
        { "unknown-tenant-id-exception", new UnknownTenantIdException("acme") },
        { "disabled-tenant-exception", new DisabledTenantException("acme") },
        { "invalid-projection-exception", new InvalidProjectionException("bad projection") },
        { "invalid-projection-exception", new InvalidProjectionException(["one", "two"]) },
        { "apply-event-exception", new ApplyEventException(new Event<AEvent>(new AEvent()), new DivideByZeroException()) },
        { "progression-progress-out-of-order-exception", new ProgressionProgressOutOfOrderException(new ShardName("Trips")) },
        { "progression-progress-out-of-order-exception", new ProgressionProgressOutOfOrderException("Trips", 10, 20) },
        { "unknown-event-type-exception", new UnknownEventTypeException("trip_started", 42) },
        { "event-deserialization-failure-exception", new EventDeserializationFailureException(42, "trip_started", new FormatException()) }
    };

    [Theory]
    [MemberData(nameof(Linked))]
    public void links_to_its_page_once_as_the_last_line_of_its_message(string page, Exception ex)
    {
        var url = ErrorReference.Root + page;

        ex.HelpLink.ShouldBe(url);
        ex.Message.ShouldEndWith(Environment.NewLine + "See " + url);
        ex.Message.Split("See " + url).Length.ShouldBe(2);
        ex.ToString().ShouldContain("See " + url);
    }

    [Theory]
    [MemberData(nameof(Linked))]
    public void the_page_it_links_to_exists_in_the_docs(string page, Exception ex)
    {
        // A link to a page that was never written is worse than no link.
        var docs = Path.Combine(findRepositoryRoot(), "docs", "errors", page + ".md");

        File.Exists(docs).ShouldBeTrue($"{ex.GetType().Name} links to {page}, but {docs} does not exist");
    }

    [Fact]
    public void a_store_subclass_with_its_own_wording_still_links_to_the_shared_page()
    {
        // Marten, Polecat and Fisher subclass these with their own messages; the page is shared.
        var ex = new StorishNonExistentStreamException(5);

        ex.Message.ShouldBe("Stream #5 is missing".WithSeeLine("non-existent-stream-exception"));
    }

    [Fact]
    public void a_dead_letter_keeps_the_link()
    {
        var ex = new EventDeserializationFailureException(42, "trip_started", new FormatException());

        ex.ToDeadLetterEvent(new ShardName("Trips")).ExceptionMessage
            .ShouldEndWith("See " + ErrorReference.Root + "event-deserialization-failure-exception");
    }

    private static string findRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory != null && !File.Exists(Path.Combine(directory.FullName, "jasperfx.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException(
            $"Could not find jasperfx.slnx above {AppContext.BaseDirectory}");
    }

    private class StorishNonExistentStreamException(object id) : NonExistentStreamException($"Stream #{id} is missing", id);
}
