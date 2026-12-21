using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Events.Documents;
using Shouldly;
using Xunit;

namespace JasperFx.Events.ComplianceTests;

/// <summary>
/// jasperfx#1469: the members of the shared document contract that no running fact checked —
/// <see cref="IDocumentWriteOperations.Insert{T}" />, <see cref="IDocumentWriteOperations.Update{T}" />,
/// <see cref="IDocumentReadOperations.CheckExistsAsync{T}" />, <see cref="IDocumentWriteOperations.StoreObjects" />,
/// <see cref="IDocumentSessionOperations.AddSaveListener" /> and
/// <see cref="IDocumentWriteOperations.AddTransactionParticipant(IDbTransactionParticipant)" />.
/// </summary>
/// <remarks>
/// <para>
/// Every session is held as the JasperFx contract, never as a store's own type, because that is the only route
/// that reaches a contract member a store has not implemented: its default throws, and a test written against the
/// store's own session would never find out.
/// </para>
/// <para>
/// Ported from Marten's <c>document_inserts</c> (<c>can_insert_all_new_documents</c>, <c>insert_sad_path</c>),
/// <c>document_updates</c> (<c>can_update_existing_documents</c>, <c>update_sad_path</c>) and
/// <c>check_document_exists</c> (the Guid and string hit and miss cases, and <c>check_exists_by_object_id</c>), and
/// from Fisher's <c>shared_session_hooks</c> (fisher#581) for <c>StoreObjects</c>, the save listener and the
/// participant. Polecat keeps parity copies of the insert, update and exists tests.
/// </para>
/// <para>
/// Insert, update, exists and <c>StoreObjects</c> run on every store. The save-listener facts are gated by
/// <c>SupportsSharedSaveListeners</c> and the participant facts by <c>SupportsSharedTransactionParticipants</c>,
/// both default false because the contract's defaults refuse. A participant here proves it ran inside the commit
/// and that a failure in it rolls the documents back; what it writes is the store's own concern, which Fisher's
/// tests cover with a table in the same database.
/// </para>
/// </remarks>
public abstract class DocumentWriteContractCompliance<TFixture> : DocumentStorageComplianceSuite<TFixture>
    where TFixture : DocumentStorageComplianceFixture, new()
{
    private static readonly Action<DocumentComplianceConfig> _configuration = config =>
    {
        config.SchemaName = "compliance_documents";
        config.AddDocumentType<ComplianceWidget>();
        config.AddDocumentType<ComplianceGadget>();
        config.AddDocumentType<ComplianceCoupon>();
        config.RegisterValueType<CouponCode>();
    };

    protected override Action<DocumentComplianceConfig> Configuration => _configuration;

    private void skipUnlessSaveListeners()
        => Assert.SkipUnless(theFixture.SupportsSharedSaveListeners,
            "This store's sessions do not implement the shared IDocumentSessionOperations.AddSaveListener");

    private void skipUnlessParticipants()
        => Assert.SkipUnless(theFixture.SupportsSharedTransactionParticipants,
            "This store's sessions do not implement the shared IDocumentWriteOperations.AddTransactionParticipant");

    private static async Task<Exception> shouldFailWithAsync(Type expected, Func<Task> action)
    {
        var exception = await Should.ThrowAsync<Exception>(action).ConfigureAwait(false);
        var found = exception is AggregateException aggregate
            ? aggregate.Flatten().InnerExceptions.FirstOrDefault(expected.IsInstanceOfType)
            : expected.IsInstanceOfType(exception) ? exception : null;

        found.ShouldNotBeNull(
            $"Expected {expected.FullName}, but the commit failed with {exception.GetType().FullName}: {exception.Message}");

        return found;
    }

    // ---- Insert ----

    [Fact]
    public async Task insert_stores_documents_that_do_not_exist_yet()
    {
        var widget = new ComplianceWidget { Id = Guid.NewGuid(), Name = "Inserted", Weight = 3 };
        var gadget = new ComplianceGadget { Id = "inserted-gadget", Kind = "lever" };

        await using (var session = LightweightSession())
        {
            session.Insert(widget);
            session.Insert(gadget);
            await session.SaveChangesAsync(Cancellation);
        }

        await using var query = QuerySession();
        (await query.LoadAsync<ComplianceWidget>(widget.Id, Cancellation)).ShouldNotBeNull().Name.ShouldBe("Inserted");
        (await query.LoadAsync<ComplianceGadget>(gadget.Id, Cancellation)).ShouldNotBeNull().Kind.ShouldBe("lever");
    }

    [Fact]
    public async Task insert_of_an_identity_that_exists_fails_and_keeps_the_stored_document()
    {
        var id = Guid.NewGuid();
        await PersistAsync(new ComplianceWidget { Id = id, Name = "Original" });

        await using (var session = LightweightSession())
        {
            session.Insert(new ComplianceWidget { Id = id, Name = "Duplicate" });

            // Insert is the call that refuses a duplicate; an upsert would quietly overwrite it
            await shouldFailWithAsync(typeof(DocumentAlreadyExistsException),
                () => session.SaveChangesAsync(Cancellation));
        }

        await using var query = QuerySession();
        (await query.LoadAsync<ComplianceWidget>(id, Cancellation)).ShouldNotBeNull().Name.ShouldBe("Original");
    }

    // ---- Update ----

    [Fact]
    public async Task update_replaces_a_document_that_exists()
    {
        var id = Guid.NewGuid();
        await PersistAsync(new ComplianceWidget { Id = id, Name = "Before", Weight = 1 });

        await using (var session = LightweightSession())
        {
            session.Update(new ComplianceWidget { Id = id, Name = "After", Weight = 2 });
            await session.SaveChangesAsync(Cancellation);
        }

        await using var query = QuerySession();
        var loaded = (await query.LoadAsync<ComplianceWidget>(id, Cancellation)).ShouldNotBeNull();
        loaded.Name.ShouldBe("After");
        loaded.Weight.ShouldBe(2);
    }

    [Fact]
    public async Task update_of_a_document_that_does_not_exist_fails_and_stores_nothing()
    {
        var id = Guid.NewGuid();

        await using (var session = LightweightSession())
        {
            session.Update(new ComplianceWidget { Id = id, Name = "Nowhere" });

            // Update is the call that refuses a missing document; an upsert would quietly create it
            await shouldFailWithAsync(theFixture.NonExistentDocumentExceptionType,
                () => session.SaveChangesAsync(Cancellation));
        }

        await using var query = QuerySession();
        (await query.LoadAsync<ComplianceWidget>(id, Cancellation)).ShouldBeNull();
    }

    // ---- CheckExistsAsync ----

    [Fact]
    public async Task check_exists_finds_a_stored_document_by_each_identity_style()
    {
        var widgetId = Guid.NewGuid();
        var couponId = new CouponCode(Guid.NewGuid());
        await PersistAsync(new ComplianceWidget { Id = widgetId, Name = "Present" });
        await PersistAsync(new ComplianceGadget { Id = "present-gadget", Kind = "cam" });
        await PersistAsync(new ComplianceCoupon { Id = couponId, Description = "Present" });

        await using var query = QuerySession();
        (await query.CheckExistsAsync<ComplianceWidget>(widgetId, Cancellation)).ShouldBeTrue();
        (await query.CheckExistsAsync<ComplianceGadget>("present-gadget", Cancellation)).ShouldBeTrue();
        (await query.CheckExistsAsync<ComplianceCoupon>(couponId, Cancellation)).ShouldBeTrue();
    }

    [Fact]
    public async Task check_exists_is_false_for_a_document_that_was_never_stored()
    {
        await using var query = QuerySession();
        (await query.CheckExistsAsync<ComplianceWidget>(Guid.NewGuid(), Cancellation)).ShouldBeFalse();
        (await query.CheckExistsAsync<ComplianceGadget>("missing-gadget", Cancellation)).ShouldBeFalse();
        (await query.CheckExistsAsync<ComplianceCoupon>(new CouponCode(Guid.NewGuid()), Cancellation))
            .ShouldBeFalse();
    }

    // ---- StoreObjects ----

    [Fact]
    public async Task store_objects_stores_each_document_as_its_runtime_type()
    {
        var widget = new ComplianceWidget { Id = Guid.NewGuid(), Name = "Mixed", Weight = 7 };
        var gadget = new ComplianceGadget { Id = "mixed-gadget", Kind = "pawl" };
        var coupon = new ComplianceCoupon { Id = new CouponCode(Guid.NewGuid()), Description = "Mixed" };

        await using (var session = LightweightSession())
        {
            // Held as object, so nothing but the runtime type can say where each one goes
            session.StoreObjects(new object[] { widget, gadget, coupon });
            await session.SaveChangesAsync(Cancellation);
        }

        await using var query = QuerySession();
        (await query.LoadAsync<ComplianceWidget>(widget.Id, Cancellation)).ShouldNotBeNull().Weight.ShouldBe(7);
        (await query.LoadAsync<ComplianceGadget>(gadget.Id, Cancellation)).ShouldNotBeNull().Kind.ShouldBe("pawl");
        (await query.LoadAsync<ComplianceCoupon>(coupon.Id, Cancellation)).ShouldNotBeNull()
            .Description.ShouldBe("Mixed");
    }

    // ---- AddSaveListener ----

    [Fact]
    public async Task a_save_listener_brackets_the_commit()
    {
        skipUnlessSaveListeners();

        var id = Guid.NewGuid();
        var listener = new RecordingSaveListener(() => existsElsewhereAsync(id));

        await using (var session = LightweightSession())
        {
            session.AddSaveListener(listener);
            session.Store(new ComplianceWidget { Id = id, Name = "Bracketed" });
            await session.SaveChangesAsync(Cancellation);
        }

        listener.Hooks.ShouldBe(["before", "after"]);

        // Not written when the before hook ran; committed and visible elsewhere when the after hook ran
        listener.Seen.ShouldBe([false, true]);
    }

    [Fact]
    public async Task a_save_listener_runs_on_every_save_of_the_session()
    {
        skipUnlessSaveListeners();

        var listener = new RecordingSaveListener();

        await using (var session = LightweightSession())
        {
            session.AddSaveListener(listener);

            session.Store(new ComplianceWidget { Id = Guid.NewGuid(), Name = "One" });
            await session.SaveChangesAsync(Cancellation);

            session.Store(new ComplianceWidget { Id = Guid.NewGuid(), Name = "Two" });
            await session.SaveChangesAsync(Cancellation);
        }

        listener.Hooks.ShouldBe(["before", "after", "before", "after"]);
    }

    /// <remarks>
    /// <see cref="IDocumentCommitListener.AfterCommitAsync" /> is after a successful commit only: a listener
    /// announcing a rolled-back transaction would announce work the database never took.
    /// </remarks>
    [Fact]
    public async Task a_save_listener_is_not_told_about_a_commit_that_failed()
    {
        skipUnlessSaveListeners();

        var id = Guid.NewGuid();
        await PersistAsync(new ComplianceWidget { Id = id, Name = "Original" });

        var listener = new RecordingSaveListener();

        await using (var session = LightweightSession())
        {
            session.AddSaveListener(listener);
            session.Insert(new ComplianceWidget { Id = id, Name = "Duplicate" });

            await shouldFailWithAsync(typeof(DocumentAlreadyExistsException),
                () => session.SaveChangesAsync(Cancellation));
        }

        listener.Hooks.ShouldNotContain("after");
    }

    // ---- AddTransactionParticipant ----

    [Fact]
    public async Task a_participant_runs_inside_the_commit_with_the_documents()
    {
        skipUnlessParticipants();

        var id = Guid.NewGuid();
        var participant = new RecordingParticipant();

        await using (var session = LightweightSession())
        {
            session.Store(new ComplianceWidget { Id = id, Name = "With a participant" });
            session.AddTransactionParticipant(participant);
            await session.SaveChangesAsync(Cancellation);
        }

        participant.Calls.ShouldBe(1);
        participant.SawConnectionAndTransaction.ShouldBeTrue();

        await using var query = QuerySession();
        (await query.LoadAsync<ComplianceWidget>(id, Cancellation)).ShouldNotBeNull();
    }

    [Fact]
    public async Task a_participant_that_throws_rolls_the_documents_back()
    {
        skipUnlessParticipants();

        var id = Guid.NewGuid();

        await using (var session = LightweightSession())
        {
            session.Store(new ComplianceWidget { Id = id, Name = "Never" });
            session.AddTransactionParticipant(new RecordingParticipant { ThenThrow = true });

            await shouldFailWithAsync(typeof(InvalidOperationException),
                () => session.SaveChangesAsync(Cancellation));
        }

        await using var query = QuerySession();
        (await query.LoadAsync<ComplianceWidget>(id, Cancellation)).ShouldBeNull();
    }

    /// <remarks>
    /// A participant writes rows the store knows nothing about, so "no documents and no events" is not an empty unit
    /// of work: <see cref="DocumentSessionHooks.HasPendingParticipants" />, and wolverine#3907's shape.
    /// </remarks>
    [Fact]
    public async Task a_participant_runs_on_an_otherwise_empty_unit_of_work()
    {
        skipUnlessParticipants();

        var participant = new RecordingParticipant();

        await using (var session = LightweightSession())
        {
            session.AddTransactionParticipant(participant);
            await session.SaveChangesAsync(Cancellation);
        }

        participant.Calls.ShouldBe(1);
    }

    /// <remarks>
    /// The contract's rule: a session saved twice must not write a participant's rows twice.
    /// </remarks>
    [Fact]
    public async Task a_participant_is_released_when_its_commit_lands()
    {
        skipUnlessParticipants();

        var participant = new RecordingParticipant();

        await using (var session = LightweightSession())
        {
            session.AddTransactionParticipant(participant);
            await session.SaveChangesAsync(Cancellation);

            session.Store(new ComplianceWidget { Id = Guid.NewGuid(), Name = "Second save" });
            await session.SaveChangesAsync(Cancellation);
        }

        participant.Calls.ShouldBe(1);
    }

    /// <summary>
    /// The outbox shape both members exist for: the before hook enlists a participant, which joins this commit.
    /// </summary>
    [Fact]
    public async Task a_participant_enlisted_from_a_save_listener_joins_the_same_commit()
    {
        skipUnlessSaveListeners();
        skipUnlessParticipants();

        var participant = new RecordingParticipant();
        var listener = new RecordingSaveListener { OnBefore = session => session.AddTransactionParticipant(participant) };

        await using (var session = LightweightSession())
        {
            session.AddSaveListener(listener);
            session.Store(new ComplianceWidget { Id = Guid.NewGuid(), Name = "Enveloped" });
            await session.SaveChangesAsync(Cancellation);
        }

        participant.Calls.ShouldBe(1);
        listener.Hooks.ShouldBe(["before", "after"]);
    }

    private async Task<bool> existsElsewhereAsync(Guid id)
    {
        await using var query = QuerySession();
        return await query.CheckExistsAsync<ComplianceWidget>(id, Cancellation).ConfigureAwait(false);
    }

    private sealed class RecordingSaveListener(Func<Task<bool>>? probe = null) : IDocumentSaveListener
    {
        public List<string> Hooks { get; } = [];

        public List<bool> Seen { get; } = [];

        public Action<IDocumentSessionOperations>? OnBefore { get; init; }

        public async Task BeforeSaveChangesAsync(IDocumentSessionOperations session, CancellationToken token)
        {
            Hooks.Add("before");
            OnBefore?.Invoke(session);
            if (probe != null) Seen.Add(await probe().ConfigureAwait(false));
        }

        public async Task AfterCommitAsync(IDocumentSessionOperations session, IDocumentChangeSet commit,
            CancellationToken token)
        {
            Hooks.Add("after");
            if (probe != null) Seen.Add(await probe().ConfigureAwait(false));
        }
    }

    private sealed class RecordingParticipant : IDbTransactionParticipant
    {
        private int _calls;

        public int Calls => _calls;

        public bool SawConnectionAndTransaction { get; private set; }

        public bool ThenThrow { get; init; }

        public Task BeforeCommitAsync(DbConnection connection, DbTransaction transaction, CancellationToken token)
        {
            Interlocked.Increment(ref _calls);
            SawConnectionAndTransaction = connection != null && transaction != null;

            if (ThenThrow)
            {
                throw new InvalidOperationException("The participant refuses this commit");
            }

            return Task.CompletedTask;
        }
    }
}
