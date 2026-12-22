using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using JasperFx.Core.Reflection;
using JasperFx.Documents;
using JasperFx.Events.Documents;
using JasperFx.Metadata;
using Shouldly;
using Xunit;

namespace JasperFx.Events.ComplianceTests;

/// <summary>
/// The document metadata a store stamps without being asked, read back through the shared marker
/// interfaces and the diagnostics surface (jasperfx#785 §5.2).
/// </summary>
/// <remarks>
/// <para>
/// No contract member is added. <see cref="ITracked" /> is already shared, a session's correlation id,
/// causation id and user name are already <see cref="IMetadataContext" />, and created / last-modified
/// already come back on <see cref="StoredDocument" />. Each group of facts is gated on what it needs:
/// <see cref="DocumentStorageComplianceFixture.SupportsTrackedDocuments" /> for the tracking facts and
/// <see cref="DocumentStorageComplianceFixture.SupportsDocumentDiagnostics" /> for the timestamps.
/// </para>
/// <para>
/// <see cref="IVersioned" /> is not repeated here; <c>GuidOptimisticConcurrencyCompliance</c> owns it.
/// Deliberately excluded, per the survey: a <c>MetadataForAsync</c> accessor (no consumer has asked for
/// one), opt-in column configuration (DDL) and <c>dotnet_type</c> (Fisher cannot map it).
/// </para>
/// <para>
/// jasperfx#1488 added three groups, each behind its own flag: metadata mapped onto document members
/// (<see cref="DocumentStorageComplianceFixture.SupportsMappedMetadataMembers" />), the created and last-modified
/// timestamp filters, which the fixture builds from the store's own marker methods
/// (<see cref="DocumentStorageComplianceFixture.SupportsMetadataTimestampQueries" />), and session headers
/// (<see cref="DocumentStorageComplianceFixture.SupportsSessionHeaders" />).
/// </para>
/// </remarks>
public abstract class DocumentMetadataCompliance<TFixture> : DocumentStorageComplianceSuite<TFixture>
    where TFixture : DocumentStorageComplianceFixture, new()
{
    private static readonly Action<DocumentComplianceConfig> _configuration = config =>
    {
        config.SchemaName = "compliance_document_metadata";
        config.AddDocumentType<ComplianceAuditedNote>();
        config.AddDocumentType<ComplianceWidget>();

        // jasperfx#1488: metadata mapped onto members, and the timestamp filters
        config.AddDocumentType<ComplianceMappedMetadataNote>();
        config.MapMetadataTo<ComplianceMappedMetadataNote>(ComplianceMetadataColumn.LastModified,
            nameof(ComplianceMappedMetadataNote.LastModified));
        config.MapMetadataTo<ComplianceMappedMetadataNote>(ComplianceMetadataColumn.CreatedAt,
            nameof(ComplianceMappedMetadataNote.CreatedOn));
        config.MapMetadataTo<ComplianceMappedMetadataNote>(ComplianceMetadataColumn.CorrelationId,
            nameof(ComplianceMappedMetadataNote.CorrelationId));
        config.MapMetadataTo<ComplianceMappedMetadataNote>(ComplianceMetadataColumn.CausationId,
            nameof(ComplianceMappedMetadataNote.CausationId));
        config.MapMetadataTo<ComplianceMappedMetadataNote>(ComplianceMetadataColumn.LastModifiedBy,
            nameof(ComplianceMappedMetadataNote.LastModifiedBy));
        config.MapMetadataTo<ComplianceMappedMetadataNote>(ComplianceMetadataColumn.Headers,
            nameof(ComplianceMappedMetadataNote.Headers));

        config.AddDocumentType<ComplianceTimestampedUser>();
        config.TrackCreatedTimestamps<ComplianceTimestampedUser>();
    };

    protected override Action<DocumentComplianceConfig> Configuration => _configuration;

    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync().ConfigureAwait(false);
        await theFixture.CleanDocumentDataAsync().ConfigureAwait(false);
    }

    private void SkipUnlessTracked()
        => Assert.SkipUnless(theFixture.SupportsTrackedDocuments,
            "This store does not stamp ITracked documents from the session (jasperfx#785).");

    private IDocumentStoreDiagnostics Diagnostics
    {
        get
        {
            Assert.SkipUnless(theFixture.SupportsDocumentDiagnostics,
                "This store does not implement IDocumentStoreDiagnostics, which is how the timestamps are read.");
            return theFixture.DocumentDiagnostics;
        }
    }

    private static readonly string WidgetType = typeof(ComplianceWidget).FullNameInCode();

    private async Task SaveTrackedAsync(ComplianceAuditedNote note, string correlationId, string causationId,
        string userName)
    {
        await using var session = LightweightSession();
        theFixture.SetSessionMetadata(session, correlationId, causationId, userName);
        session.Store(note);
        await session.SaveChangesAsync(Cancellation);
    }

    private async Task<ComplianceAuditedNote> LoadNoteAsync(Guid id)
    {
        await using var query = QuerySession();
        return (await query.LoadAsync<ComplianceAuditedNote>(id, Cancellation)).ShouldNotBeNull();
    }

    // ------------------------------------------------------------ ITracked

    [Fact]
    public async Task a_tracked_document_carries_the_sessions_metadata()
    {
        SkipUnlessTracked();
        var note = new ComplianceAuditedNote { Id = Guid.NewGuid(), Text = "first" };

        await SaveTrackedAsync(note, "correlation-1", "causation-1", "alice");

        var loaded = await LoadNoteAsync(note.Id);
        loaded.CorrelationId.ShouldBe("correlation-1");
        loaded.CausationId.ShouldBe("causation-1");
        loaded.LastModifiedBy.ShouldBe("alice");
    }

    [Fact]
    public async Task the_session_wins_over_values_already_on_the_document()
    {
        SkipUnlessTracked();
        var note = new ComplianceAuditedNote
        {
            Id = Guid.NewGuid(), Text = "stale", CorrelationId = "on-the-document", CausationId = "on-the-document",
            LastModifiedBy = "on-the-document"
        };

        await SaveTrackedAsync(note, "correlation-2", "causation-2", "bob");

        var loaded = await LoadNoteAsync(note.Id);
        loaded.CorrelationId.ShouldBe("correlation-2");
        loaded.CausationId.ShouldBe("causation-2");
        loaded.LastModifiedBy.ShouldBe("bob");
    }

    [Fact]
    public async Task each_save_restamps_the_tracking_metadata()
    {
        SkipUnlessTracked();
        var note = new ComplianceAuditedNote { Id = Guid.NewGuid(), Text = "first" };
        await SaveTrackedAsync(note, "correlation-a", "causation-a", "alice");

        var edited = await LoadNoteAsync(note.Id);
        edited.Text = "second";
        await SaveTrackedAsync(edited, "correlation-b", "causation-b", "bob");

        var loaded = await LoadNoteAsync(note.Id);
        loaded.Text.ShouldBe("second");
        loaded.CorrelationId.ShouldBe("correlation-b");
        loaded.CausationId.ShouldBe("causation-b");
        loaded.LastModifiedBy.ShouldBe("bob");
    }

    // ------------------------------------------------------------ timestamps

    [Fact]
    public async Task created_does_not_move_on_an_update()
    {
        var diagnostics = Diagnostics;
        var widget = new ComplianceWidget { Id = Guid.NewGuid(), Name = "original" };
        await PersistAsync(widget);
        var before = (await diagnostics.LoadDocumentAsync(WidgetType, widget.Id.ToString(), null, Cancellation))!;
        Assert.SkipWhen(before.Created is null, "This store does not track a created timestamp for the type.");

        await Task.Delay(50, Cancellation);
        widget.Name = "edited";
        await PersistAsync(widget);

        var after = (await diagnostics.LoadDocumentAsync(WidgetType, widget.Id.ToString(), null, Cancellation))!;
        after.Created.ShouldBe(before.Created);
    }

    [Fact]
    public async Task last_modified_moves_forward_on_an_update()
    {
        var diagnostics = Diagnostics;
        var widget = new ComplianceWidget { Id = Guid.NewGuid(), Name = "original" };
        await PersistAsync(widget);
        var before = (await diagnostics.LoadDocumentAsync(WidgetType, widget.Id.ToString(), null, Cancellation))!;

        await Task.Delay(50, Cancellation);
        widget.Name = "edited";
        await PersistAsync(widget);

        var after = (await diagnostics.LoadDocumentAsync(WidgetType, widget.Id.ToString(), null, Cancellation))!;
        after.LastModified.ShouldNotBeNull();
        after.LastModified!.Value.ShouldBeGreaterThan(before.LastModified!.Value);
    }

    // ------------------------------------------------------------ metadata mapped onto members (jasperfx#1488)

    private void SkipUnlessMapped()
        => Assert.SkipUnless(theFixture.SupportsMappedMetadataMembers,
            "This store does not map metadata columns onto document members (SupportsMappedMetadataMembers).");

    private void SkipUnlessHeaders()
        => Assert.SkipUnless(theFixture.SupportsSessionHeaders,
            "This store's session does not carry user-defined headers (SupportsSessionHeaders).");

    private async Task SaveMappedAsync(ComplianceMappedMetadataNote note, string? correlationId = null,
        string? causationId = null, string? userName = null, Action<IDocumentSessionOperations>? beforeSave = null)
    {
        await using var session = LightweightSession();
        theFixture.SetSessionMetadata(session, correlationId, causationId, userName);
        beforeSave?.Invoke(session);
        session.Store(note);
        await session.SaveChangesAsync(Cancellation);
    }

    private async Task<ComplianceMappedMetadataNote> LoadMappedAsync(Guid id)
    {
        await using var query = QuerySession();
        return (await query.LoadAsync<ComplianceMappedMetadataNote>(id, Cancellation)).ShouldNotBeNull();
    }

    // Ported from: Marten Metadata/flexible_document_metadata.cs::when_mapping_to_the_correlation_tracking
    // (save_and_load_metadata_causation, save_and_load_metadata_correlation, save_and_load_metadata_last_modified_by:
    // the loaded-document halves)
    [Fact]
    public async Task mapped_tracking_metadata_is_read_onto_the_document()
    {
        SkipUnlessMapped();
        var note = new ComplianceMappedMetadataNote { Id = Guid.NewGuid(), Text = "mapped" };

        await SaveMappedAsync(note, "The Correlation", "The Cause", "Last Person");

        var loaded = await LoadMappedAsync(note.Id);
        loaded.CorrelationId.ShouldBe("The Correlation");
        loaded.CausationId.ShouldBe("The Cause");
        loaded.LastModifiedBy.ShouldBe("Last Person");

        // The query path reads the same columns as a load
        await using var query = QuerySession();
        var queried = (await query.Query<ComplianceMappedMetadataNote>().Where(x => x.Id == note.Id)
            .ToListAsync(Cancellation)).Single();
        queried.CorrelationId.ShouldBe("The Correlation");
        queried.CausationId.ShouldBe("The Cause");
        queried.LastModifiedBy.ShouldBe("Last Person");
    }

    [Fact]
    public async Task each_save_restamps_the_mapped_tracking_metadata()
    {
        SkipUnlessMapped();
        var note = new ComplianceMappedMetadataNote { Id = Guid.NewGuid(), Text = "first" };
        await SaveMappedAsync(note, "correlation-a", "causation-a", "alice");

        var edited = await LoadMappedAsync(note.Id);
        edited.Text = "second";
        await SaveMappedAsync(edited, "correlation-b", "causation-b", "bob");

        var loaded = await LoadMappedAsync(note.Id);
        loaded.Text.ShouldBe("second");
        loaded.CorrelationId.ShouldBe("correlation-b");
        loaded.CausationId.ShouldBe("causation-b");
        loaded.LastModifiedBy.ShouldBe("bob");
    }

    // Ported from: Marten Metadata/projecting_metadata_to_documents.cs::doc_metadata_is_read_only_on_store (the
    // last-modified half) and doc_metadata_is_mapped_for_conjoined_tenant (a stale LastModified on the document)
    [Fact]
    public async Task values_on_the_document_do_not_override_the_mapped_metadata()
    {
        SkipUnlessMapped();
        var note = new ComplianceMappedMetadataNote
        {
            Id = Guid.NewGuid(), Text = "stale", LastModified = DateTimeOffset.UtcNow.AddYears(-1),
            CreatedOn = DateTimeOffset.UtcNow.AddYears(-2), CorrelationId = "on-the-document",
            CausationId = "on-the-document", LastModifiedBy = "on-the-document"
        };

        await SaveMappedAsync(note, "correlation-1", "causation-1", "carol");

        var loaded = await LoadMappedAsync(note.Id);
        (DateTimeOffset.UtcNow - loaded.LastModified).Duration().ShouldBeLessThan(TimeSpan.FromMinutes(1));
        (DateTimeOffset.UtcNow - loaded.CreatedOn).Duration().ShouldBeLessThan(TimeSpan.FromMinutes(1));
        loaded.CorrelationId.ShouldBe("correlation-1");
        loaded.CausationId.ShouldBe("causation-1");
        loaded.LastModifiedBy.ShouldBe("carol");
    }

    // Ported from: Marten Metadata/projecting_metadata_to_documents.cs::doc_has_projected_data_after_storage;
    // flexible_document_metadata.cs::when_mapping_to_the_version_and_others
    [Fact]
    public async Task mapped_last_modified_is_read_onto_the_document_and_moves_forward()
    {
        SkipUnlessMapped();
        var note = new ComplianceMappedMetadataNote { Id = Guid.NewGuid(), Text = "first" };
        await SaveMappedAsync(note);

        var first = await LoadMappedAsync(note.Id);
        first.LastModified.ShouldNotBe(default);
        (DateTimeOffset.UtcNow - first.LastModified).Duration().ShouldBeLessThan(TimeSpan.FromMinutes(1));

        await Task.Delay(50, Cancellation);
        first.Text = "second";
        await SaveMappedAsync(first);

        var second = await LoadMappedAsync(note.Id);
        second.LastModified.ShouldBeGreaterThan(first.LastModified);
    }

    // Ported from: Marten Metadata/flexible_document_metadata.cs::when_mapping_to_the_created_at_metadata
    // (created_at_is_populated_on_query_only, created_at_is_immutable_across_updates)
    [Fact]
    public async Task mapped_created_is_read_onto_the_document_and_never_moves()
    {
        SkipUnlessMapped();
        var note = new ComplianceMappedMetadataNote { Id = Guid.NewGuid(), Text = "first" };
        await SaveMappedAsync(note);

        var first = await LoadMappedAsync(note.Id);
        first.CreatedOn.ShouldNotBe(default);
        (DateTimeOffset.UtcNow - first.CreatedOn).Duration().ShouldBeLessThan(TimeSpan.FromMinutes(1));

        await Task.Delay(50, Cancellation);
        first.Text = "renamed";
        await SaveMappedAsync(first);

        var afterUpdate = await LoadMappedAsync(note.Id);
        afterUpdate.Text.ShouldBe("renamed");
        afterUpdate.CreatedOn.ShouldBe(first.CreatedOn);
    }

    // Ported from: Marten Metadata/flexible_document_metadata.cs::when_using_the_user_defined_header_metadata
    // (save_and_load_and_see_header_values). A header's value is compared as text: how a store deserializes an object
    // value (a boxed number, a JSON element) is its own business.
    [Fact]
    public async Task mapped_headers_carry_the_sessions_headers()
    {
        SkipUnlessMapped();
        SkipUnlessHeaders();
        var note = new ComplianceMappedMetadataNote { Id = Guid.NewGuid(), Text = "headed" };

        await SaveMappedAsync(note, beforeSave: session =>
        {
            theFixture.SetSessionHeader(session, "name", "Jeremy");
            theFixture.SetSessionHeader(session, "hour", 5);
        });

        var loaded = await LoadMappedAsync(note.Id);
        loaded.Headers.ShouldNotBeNull();
        loaded.Headers!["name"].ToString().ShouldBe("Jeremy");
        loaded.Headers["hour"].ToString().ShouldBe("5");
    }

    // Ported from: Marten Metadata/getting_and_setting_headers.cs (set_and_get_metadata, get_empty_metadata)
    [Fact]
    public async Task a_session_header_reads_back_through_the_metadata_context()
    {
        SkipUnlessHeaders();
        await using var session = LightweightSession();
        var context = session.ShouldBeAssignableTo<IMetadataContext>()!;

        (context.Headers is null || !context.Headers.ContainsKey("a")).ShouldBeTrue();

        theFixture.SetSessionHeader(session, "a", 1);

        context.Headers.ShouldNotBeNull();
        context.Headers!["a"].ShouldBe(1);
        context.Headers.ContainsKey("b").ShouldBeFalse();
    }

    // ------------------------------------------------------------ timestamp filters (jasperfx#1488)

    private static readonly string UserType = typeof(ComplianceTimestampedUser).FullNameInCode();

    private void SkipUnlessTimestampQueries()
        => Assert.SkipUnless(theFixture.SupportsMetadataTimestampQueries,
            "This store's fixture does not apply the metadata timestamp filters (SupportsMetadataTimestampQueries).");

    private static DateTimeOffset LastModifiedOf(StoredDocument stored)
    {
        stored.LastModified.ShouldNotBeNull("The store reports no last-modified timestamp through its diagnostics.");
        return stored.LastModified!.Value;
    }

    private static ComplianceTimestampedUser User(string name) => new() { Id = Guid.NewGuid(), UserName = name };

    private async Task<StoredDocument> StoredUserAsync(ComplianceTimestampedUser user)
        => (await Diagnostics.LoadDocumentAsync(UserType, user.Id.ToString(), null, Cancellation)).ShouldNotBeNull();

    private async Task<IReadOnlyList<string>> UserNamesAsync(ComplianceTimestampFilter filter, DateTimeOffset instant,
        string? except = null)
    {
        await using var query = QuerySession();
        var users = theFixture.ApplyMetadataTimestampFilter(query.Query<ComplianceTimestampedUser>(), filter, instant);
        if (except is not null)
        {
            users = users.Where(x => x.UserName != except);
        }

        return (await users.OrderBy(x => x.UserName).ToListAsync(Cancellation)).Select(x => x.UserName).ToList();
    }

    // Ported from: Marten Metadata/last_modified_queries.cs::query_modified_since_docs; Polecat
    // Metadata/modified_since_and_before_queries.cs::modified_since_filters_documents; Fisher
    // Linq/marker_operators.cs::modified_since_and_before
    [Fact]
    public async Task modified_since_finds_the_documents_written_after_the_instant()
    {
        SkipUnlessTimestampQueries();
        var (foo, bar, baz, jack) = (User("foo"), User("bar"), User("baz"), User("jack"));
        await PersistAsync(foo, bar, baz, jack);

        var epoch = LastModifiedOf(await StoredUserAsync(jack));
        await Task.Delay(50, Cancellation);
        await PersistAsync(baz, jack);

        (await UserNamesAsync(ComplianceTimestampFilter.ModifiedSince, epoch)).ShouldBe(new[] { "baz", "jack" });
        (await UserNamesAsync(ComplianceTimestampFilter.ModifiedSince, epoch, except: "baz")).ShouldBe(new[] { "jack" });
    }

    // Ported from: Marten Metadata/last_modified_queries.cs::query_modified_before_docs; Polecat
    // Metadata/modified_since_and_before_queries.cs::modified_before_filters_documents; Fisher
    // Linq/marker_operators.cs::modified_since_and_before
    [Fact]
    public async Task modified_before_finds_the_documents_last_written_before_the_instant()
    {
        SkipUnlessTimestampQueries();
        var (foo, bar, baz, jack) = (User("foo"), User("bar"), User("baz"), User("jack"));
        await PersistAsync(foo, bar, baz, jack);
        await Task.Delay(50, Cancellation);
        await PersistAsync(baz, jack);

        var epoch = LastModifiedOf(await StoredUserAsync(jack));

        (await UserNamesAsync(ComplianceTimestampFilter.ModifiedBefore, epoch)).ShouldBe(new[] { "bar", "foo" });
        (await UserNamesAsync(ComplianceTimestampFilter.ModifiedBefore, epoch, except: "bar")).ShouldBe(new[] { "foo" });
    }

    // Ported from: Marten Metadata/created_timestamp_queries.cs::query_created_since_docs; Polecat
    // Metadata/created_at_tests.cs::created_since_linq_filter
    [Fact]
    public async Task created_since_finds_the_documents_created_after_the_instant()
    {
        SkipUnlessTimestampQueries();
        var (foo, bar, baz, jack) = (User("foo"), User("bar"), User("baz"), User("jack"));
        await PersistAsync(foo, bar);

        var created = (await StoredUserAsync(bar)).Created;
        Assert.SkipWhen(created is null, "This store does not record a created timestamp for the type.");
        await Task.Delay(50, Cancellation);
        await PersistAsync(baz, jack);

        (await UserNamesAsync(ComplianceTimestampFilter.CreatedSince, created!.Value)).ShouldBe(new[] { "baz", "jack" });
        (await UserNamesAsync(ComplianceTimestampFilter.CreatedSince, created.Value, except: "baz"))
            .ShouldBe(new[] { "jack" });
    }

    // Ported from: Marten Metadata/created_timestamp_queries.cs::query_created_before_docs; Polecat
    // Metadata/created_at_tests.cs::created_before_linq_filter
    [Fact]
    public async Task created_before_finds_the_documents_created_before_the_instant()
    {
        SkipUnlessTimestampQueries();
        var (foo, bar, baz, jack) = (User("foo"), User("bar"), User("baz"), User("jack"));
        await PersistAsync(foo, bar);
        await Task.Delay(50, Cancellation);
        await PersistAsync(baz, jack);

        var created = (await StoredUserAsync(jack)).Created;
        Assert.SkipWhen(created is null, "This store does not record a created timestamp for the type.");

        (await UserNamesAsync(ComplianceTimestampFilter.CreatedBefore, created!.Value)).ShouldBe(new[] { "bar", "foo" });
        (await UserNamesAsync(ComplianceTimestampFilter.CreatedBefore, created.Value, except: "bar"))
            .ShouldBe(new[] { "foo" });

        // An update does not move the created timestamp the filter reads
        await Task.Delay(50, Cancellation);
        await PersistAsync(foo);
        (await UserNamesAsync(ComplianceTimestampFilter.CreatedBefore, created.Value)).ShouldBe(new[] { "bar", "foo" });
    }
}
