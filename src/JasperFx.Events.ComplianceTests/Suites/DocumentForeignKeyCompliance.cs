using System;
using System.Threading.Tasks;
using JasperFx.Events.Documents;
using Shouldly;
using Xunit;

namespace JasperFx.Events.ComplianceTests;

#region Foreign key documents

/// <summary>The referenced document of <see cref="DocumentForeignKeyCompliance{TFixture}" />.</summary>
public class ComplianceFkAuthor
{
    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;
}

/// <summary>References an author with the default delete action: a referenced author cannot be deleted.</summary>
public class ComplianceFkIssue
{
    public Guid Id { get; set; }
    public Guid? AuthorId { get; set; }
    public string Title { get; set; } = string.Empty;
}

/// <summary>References an author with <c>ON DELETE CASCADE</c>.</summary>
public class ComplianceFkComment
{
    public Guid Id { get; set; }
    public Guid? AuthorId { get; set; }
    public string Text { get; set; } = string.Empty;
}

/// <summary>
/// Keyed by the id of the author it belongs to, with that identity as the foreign key: a profile exists only
/// alongside its author.
/// </summary>
public class ComplianceFkProfile
{
    public Guid Id { get; set; }
    public string Bio { get; set; } = string.Empty;
}

/// <summary>The second referenced document of the hierarchy fact.</summary>
public class ComplianceFkBoard
{
    public Guid Id { get; set; }
}

/// <summary>
/// A hierarchy root carrying two foreign keys, after Marten's <c>Bug_1429_fk_ordering_problems</c>: the store
/// has to order the sub-classes' inserts after both referenced documents.
/// </summary>
public class ComplianceFkCard
{
    public Guid Id { get; set; }
    public Guid AuthorId { get; set; }
    public Guid BoardId { get; set; }
}

public class ComplianceFkTaskCard : ComplianceFkCard
{
    public string Task { get; set; } = string.Empty;
}

public class ComplianceFkNoteCard : ComplianceFkCard
{
    public string Note { get; set; } = string.Empty;
}

/// <summary>References a row of a table the store does not own, by an integer key.</summary>
public class ComplianceFkInvoice
{
    public Guid Id { get; set; }
    public int? CustomerCode { get; set; }
}

#endregion

/// <summary>
/// Foreign keys between documents, and from a document to a table outside the store (jasperfx#1488, part 2).
/// </summary>
/// <remarks>
/// <para>
/// Ported from Marten's <c>CoreTests.ForeignKeys.foreign_keys</c> and <c>Bug_1429_fk_ordering_problems</c>, with
/// Polecat's <c>document_foreign_key_tests</c> and Fisher's <c>document_foreign_keys</c> checked for the same
/// behaviour. Three things are pinned: the constraint is real (a write that would break it is refused at
/// <c>SaveChangesAsync</c>), the store orders the writes of one unit of work so that a valid change set never
/// trips it whatever order the session was given them in, and deleting a referenced document does what the key
/// declares (refused by default, the referencing documents removed with it under cascade).
/// </para>
/// <para>
/// Left with the stores: the DDL itself (constraint names, the index on the referencing column, re-applying the
/// configuration), cycle detection between declared keys, and keys on a custom identity member. Those are
/// declaration and schema concerns whose shape differs per store, not behaviour of the session.
/// </para>
/// </remarks>
[RequiresCapability(nameof(DocumentStorageComplianceFixture.SupportsDocumentForeignKeys))]
public abstract class DocumentForeignKeyCompliance<TFixture> : DocumentStorageComplianceSuite<TFixture>
    where TFixture : DocumentStorageComplianceFixture, new()
{
    /// <summary>The external table of the external-table facts, in the store's own schema.</summary>
    public const string ExternalTableName = "compliance_fk_customers";

    private static readonly Action<DocumentComplianceConfig> _configuration = config =>
    {
        config.SchemaName = "compliance_foreign_keys";
        config.AddDocumentType<ComplianceFkAuthor>();
        config.AddDocumentType<ComplianceFkIssue>();
        config.AddDocumentType<ComplianceFkComment>();

        config.AddForeignKey<ComplianceFkIssue, ComplianceFkAuthor>(nameof(ComplianceFkIssue.AuthorId));
        config.AddForeignKey<ComplianceFkComment, ComplianceFkAuthor>(nameof(ComplianceFkComment.AuthorId),
            cascadeDeletes: true);
    };

    private static readonly Action<DocumentComplianceConfig> _identityConfiguration = config =>
    {
        config.SchemaName = "compliance_foreign_keys_identity";
        config.AddDocumentType<ComplianceFkAuthor>();
        config.AddDocumentType<ComplianceFkProfile>();

        config.AddForeignKey<ComplianceFkProfile, ComplianceFkAuthor>(nameof(ComplianceFkProfile.Id),
            cascadeDeletes: true);
    };

    private static readonly Action<DocumentComplianceConfig> _hierarchyConfiguration = config =>
    {
        config.SchemaName = "compliance_foreign_keys_hierarchy";
        config.AddDocumentType<ComplianceFkAuthor>();
        config.AddDocumentType<ComplianceFkBoard>();
        config.AddDocumentType<ComplianceFkCard>();
        config.AddSubClass<ComplianceFkCard, ComplianceFkTaskCard>();
        config.AddSubClass<ComplianceFkCard, ComplianceFkNoteCard>();

        config.AddForeignKey<ComplianceFkCard, ComplianceFkAuthor>(nameof(ComplianceFkCard.AuthorId));
        config.AddForeignKey<ComplianceFkCard, ComplianceFkBoard>(nameof(ComplianceFkCard.BoardId));
    };

    private static readonly Action<DocumentComplianceConfig> _externalConfiguration = config =>
    {
        config.SchemaName = "compliance_foreign_keys_external";
        config.AddDocumentType<ComplianceFkInvoice>();

        config.AddExternalForeignKey<ComplianceFkInvoice>(nameof(ComplianceFkInvoice.CustomerCode),
            ExternalTableName, "code");
    };

    protected override Action<DocumentComplianceConfig> Configuration => _configuration;

    // A store without foreign keys must not be asked to build a store that declares them
    public override async ValueTask InitializeAsync()
    {
        if (theFixture.SupportsDocumentForeignKeys)
        {
            await base.InitializeAsync().ConfigureAwait(false);
        }
        else
        {
            await theFixture.InitializeAsync().ConfigureAwait(false);
        }
    }

    private void skipUnlessSupported()
        => Assert.SkipUnless(theFixture.SupportsDocumentForeignKeys,
            "This document store does not enforce foreign keys between documents.");

    private async Task useConfigurationAsync(Action<DocumentComplianceConfig> configuration)
    {
        await theFixture.ConfigureAsync(configuration).ConfigureAwait(false);
        await theFixture.CleanDocumentDataAsync().ConfigureAwait(false);
    }

    private async Task shouldBeRefusedAsync(Func<IDocumentSessionOperations, Task> write)
    {
        var ex = await Should.ThrowAsync<Exception>(async () =>
        {
            await using var session = LightweightSession();
            await write(session);
            await session.SaveChangesAsync(Cancellation);
        });

        ex.ShouldBeAssignableTo(theFixture.ForeignKeyViolationExceptionType);
    }

    private async Task<T?> loadAsync<T>(Guid id) where T : notnull
    {
        await using var query = QuerySession();
        return await query.LoadAsync<T>(id, Cancellation);
    }

    [Fact]
    public async Task a_document_with_no_reference_is_unconstrained()
    {
        skipUnlessSupported();
        var issue = new ComplianceFkIssue { Id = Guid.NewGuid(), Title = "Unassigned" };
        await PersistAsync(issue);

        (await loadAsync<ComplianceFkIssue>(issue.Id)).ShouldNotBeNull().AuthorId.ShouldBeNull();
    }

    [Fact]
    public async Task a_reference_to_an_existing_document_is_accepted()
    {
        skipUnlessSupported();
        var author = new ComplianceFkAuthor { Id = Guid.NewGuid(), Name = "Ann" };
        await PersistAsync(author);

        var issue = new ComplianceFkIssue { Id = Guid.NewGuid(), AuthorId = author.Id };
        await PersistAsync(issue);

        (await loadAsync<ComplianceFkIssue>(issue.Id)).ShouldNotBeNull().AuthorId.ShouldBe(author.Id);
    }

    [Fact]
    public async Task a_reference_to_a_missing_document_is_refused()
    {
        skipUnlessSupported();
        var issue = new ComplianceFkIssue { Id = Guid.NewGuid(), AuthorId = Guid.NewGuid() };

        await shouldBeRefusedAsync(session =>
        {
            session.Insert(issue);
            return Task.CompletedTask;
        });

        (await loadAsync<ComplianceFkIssue>(issue.Id)).ShouldBeNull();
    }

    [Fact]
    public async Task a_reference_can_move_to_another_existing_document()
    {
        skipUnlessSupported();
        var first = new ComplianceFkAuthor { Id = Guid.NewGuid(), Name = "First" };
        var second = new ComplianceFkAuthor { Id = Guid.NewGuid(), Name = "Second" };
        var issue = new ComplianceFkIssue { Id = Guid.NewGuid(), AuthorId = first.Id };

        await using (var session = LightweightSession())
        {
            session.Store(first, second);
            session.Store(issue);
            await session.SaveChangesAsync(Cancellation);
        }

        issue.AuthorId = second.Id;
        await PersistAsync(issue);

        (await loadAsync<ComplianceFkIssue>(issue.Id)).ShouldNotBeNull().AuthorId.ShouldBe(second.Id);
    }

    [Fact]
    public async Task a_reference_can_be_cleared()
    {
        skipUnlessSupported();
        var author = new ComplianceFkAuthor { Id = Guid.NewGuid(), Name = "Ann" };
        var issue = new ComplianceFkIssue { Id = Guid.NewGuid(), AuthorId = author.Id };

        await using (var session = LightweightSession())
        {
            session.Store(author);
            session.Store(issue);
            await session.SaveChangesAsync(Cancellation);
        }

        issue.AuthorId = null;
        await PersistAsync(issue);

        (await loadAsync<ComplianceFkIssue>(issue.Id)).ShouldNotBeNull().AuthorId.ShouldBeNull();
    }

    [Fact]
    public async Task moving_a_reference_to_a_missing_document_is_refused()
    {
        skipUnlessSupported();
        var author = new ComplianceFkAuthor { Id = Guid.NewGuid(), Name = "Ann" };
        var issue = new ComplianceFkIssue { Id = Guid.NewGuid(), AuthorId = author.Id };

        await using (var session = LightweightSession())
        {
            session.Store(author);
            session.Store(issue);
            await session.SaveChangesAsync(Cancellation);
        }

        var moved = new ComplianceFkIssue { Id = issue.Id, AuthorId = Guid.NewGuid() };
        await shouldBeRefusedAsync(session =>
        {
            session.Update(moved);
            return Task.CompletedTask;
        });

        (await loadAsync<ComplianceFkIssue>(issue.Id)).ShouldNotBeNull().AuthorId.ShouldBe(author.Id);
    }

    [Fact]
    public async Task deleting_the_referencing_document_leaves_the_referenced_one()
    {
        skipUnlessSupported();
        var author = new ComplianceFkAuthor { Id = Guid.NewGuid(), Name = "Ann" };
        var issue = new ComplianceFkIssue { Id = Guid.NewGuid(), AuthorId = author.Id };

        await using (var session = LightweightSession())
        {
            session.Store(author);
            session.Store(issue);
            await session.SaveChangesAsync(Cancellation);
        }

        await using (var session = LightweightSession())
        {
            session.Delete(issue);
            await session.SaveChangesAsync(Cancellation);
        }

        (await loadAsync<ComplianceFkIssue>(issue.Id)).ShouldBeNull();
        (await loadAsync<ComplianceFkAuthor>(author.Id)).ShouldNotBeNull();
    }

    [Fact]
    public async Task deleting_a_referenced_document_is_refused_by_default()
    {
        skipUnlessSupported();
        var author = new ComplianceFkAuthor { Id = Guid.NewGuid(), Name = "Ann" };
        var issue = new ComplianceFkIssue { Id = Guid.NewGuid(), AuthorId = author.Id };

        await using (var session = LightweightSession())
        {
            session.Store(author);
            session.Store(issue);
            await session.SaveChangesAsync(Cancellation);
        }

        await shouldBeRefusedAsync(session =>
        {
            session.Delete<ComplianceFkAuthor>(author.Id);
            return Task.CompletedTask;
        });

        (await loadAsync<ComplianceFkAuthor>(author.Id)).ShouldNotBeNull();
        (await loadAsync<ComplianceFkIssue>(issue.Id)).ShouldNotBeNull();
    }

    [Fact]
    public async Task deleting_a_referenced_document_cascades_when_the_key_says_so()
    {
        skipUnlessSupported();
        var author = new ComplianceFkAuthor { Id = Guid.NewGuid(), Name = "Ann" };
        var comment = new ComplianceFkComment { Id = Guid.NewGuid(), AuthorId = author.Id, Text = "First!" };
        var unrelated = new ComplianceFkComment { Id = Guid.NewGuid(), Text = "Anonymous" };

        await using (var session = LightweightSession())
        {
            session.Store(author);
            session.Store(comment, unrelated);
            await session.SaveChangesAsync(Cancellation);
        }

        await using (var session = LightweightSession())
        {
            session.Delete<ComplianceFkAuthor>(author.Id);
            await session.SaveChangesAsync(Cancellation);
        }

        (await loadAsync<ComplianceFkAuthor>(author.Id)).ShouldBeNull();
        (await loadAsync<ComplianceFkComment>(comment.Id)).ShouldBeNull();
        (await loadAsync<ComplianceFkComment>(unrelated.Id)).ShouldNotBeNull();
    }

    /// <summary>
    /// The referencing document is handed to the session before the document it references, in one unit of work.
    /// </summary>
    [Fact]
    public async Task inserts_are_ordered_so_a_reference_never_precedes_its_document()
    {
        skipUnlessSupported();
        var author = new ComplianceFkAuthor { Id = Guid.NewGuid(), Name = "Ann" };
        var issue = new ComplianceFkIssue { Id = Guid.NewGuid(), AuthorId = author.Id };

        await using (var session = LightweightSession())
        {
            session.Store(issue);
            session.Store(author);
            await session.SaveChangesAsync(Cancellation);
        }

        (await loadAsync<ComplianceFkIssue>(issue.Id)).ShouldNotBeNull().AuthorId.ShouldBe(author.Id);
    }

    /// <summary>
    /// The referenced document is deleted before the document that references it, in one unit of work. Valid as a
    /// change set, so the store has to delete the referencing document first.
    /// </summary>
    [Fact]
    public async Task deletes_are_ordered_so_a_document_outlives_its_references()
    {
        skipUnlessSupported();
        var author = new ComplianceFkAuthor { Id = Guid.NewGuid(), Name = "Ann" };
        var issue = new ComplianceFkIssue { Id = Guid.NewGuid(), AuthorId = author.Id };

        await using (var session = LightweightSession())
        {
            session.Store(author);
            session.Store(issue);
            await session.SaveChangesAsync(Cancellation);
        }

        await using (var session = LightweightSession())
        {
            session.Delete<ComplianceFkAuthor>(author.Id);
            session.Delete<ComplianceFkIssue>(issue.Id);
            await session.SaveChangesAsync(Cancellation);
        }

        (await loadAsync<ComplianceFkAuthor>(author.Id)).ShouldBeNull();
        (await loadAsync<ComplianceFkIssue>(issue.Id)).ShouldBeNull();
    }

    /// <summary>
    /// A document keyed by the id of the document it references (Marten's <c>id_can_be_a_foreign_key</c>).
    /// </summary>
    [Fact]
    public async Task the_identity_can_be_the_foreign_key()
    {
        skipUnlessSupported();
        Assert.SkipUnless(theFixture.SupportsForeignKeyOnIdentity,
            "This document store cannot make a document's own identity a foreign key.");

        await useConfigurationAsync(_identityConfiguration);

        var author = new ComplianceFkAuthor { Id = Guid.NewGuid(), Name = "Ann" };
        var profile = new ComplianceFkProfile { Id = author.Id, Bio = "Writes things" };

        await using (var session = LightweightSession())
        {
            session.Store(profile);
            session.Store(author);
            await session.SaveChangesAsync(Cancellation);
        }

        (await loadAsync<ComplianceFkProfile>(profile.Id)).ShouldNotBeNull();

        await shouldBeRefusedAsync(session =>
        {
            session.Insert(new ComplianceFkProfile { Id = Guid.NewGuid(), Bio = "Nobody" });
            return Task.CompletedTask;
        });

        await using (var session = LightweightSession())
        {
            session.Delete<ComplianceFkAuthor>(author.Id);
            await session.SaveChangesAsync(Cancellation);
        }

        (await loadAsync<ComplianceFkProfile>(profile.Id)).ShouldBeNull();
    }

    /// <summary>
    /// Marten's <c>Bug_1429_fk_ordering_problems</c>: sub-classes in one hierarchy table, each referencing two other
    /// documents, with one of the referenced documents handed to the session last.
    /// </summary>
    [Fact]
    public async Task sub_classes_referencing_two_documents_are_written_after_both()
    {
        skipUnlessSupported();
        Assert.SkipUnless(theFixture.SupportsDocumentHierarchies,
            "This document store does not keep sub-classes in their root's table.");

        await useConfigurationAsync(_hierarchyConfiguration);

        var author = new ComplianceFkAuthor { Id = Guid.NewGuid(), Name = "Ann" };
        var board = new ComplianceFkBoard { Id = Guid.NewGuid() };
        var task = new ComplianceFkTaskCard
        {
            Id = Guid.NewGuid(), AuthorId = author.Id, BoardId = board.Id, Task = "Write the suite"
        };
        var note = new ComplianceFkNoteCard
        {
            Id = Guid.NewGuid(), AuthorId = author.Id, BoardId = board.Id, Note = "Remember Fisher"
        };

        await using (var session = LightweightSession())
        {
            session.Store(author);
            session.Store<ComplianceFkCard>(task);
            session.Store<ComplianceFkCard>(note);
            session.Store(board);
            await session.SaveChangesAsync(Cancellation);
        }

        (await loadAsync<ComplianceFkCard>(task.Id)).ShouldBeOfType<ComplianceFkTaskCard>().BoardId.ShouldBe(board.Id);
        (await loadAsync<ComplianceFkCard>(note.Id)).ShouldBeOfType<ComplianceFkNoteCard>().AuthorId.ShouldBe(author.Id);
    }

    [Fact]
    public async Task a_reference_to_an_existing_external_row_is_accepted()
    {
        skipUnlessSupported();
        Assert.SkipUnless(theFixture.SupportsExternalTableForeignKeys,
            "This document store cannot declare a foreign key to a table it does not own.");

        await useConfigurationAsync(_externalConfiguration);
        await theFixture.InsertExternalRowsAsync(ExternalTableName, 1, 2);

        var invoice = new ComplianceFkInvoice { Id = Guid.NewGuid(), CustomerCode = 2 };
        await PersistAsync(invoice);

        (await loadAsync<ComplianceFkInvoice>(invoice.Id)).ShouldNotBeNull().CustomerCode.ShouldBe(2);
    }

    [Fact]
    public async Task a_reference_to_a_missing_external_row_is_refused()
    {
        skipUnlessSupported();
        Assert.SkipUnless(theFixture.SupportsExternalTableForeignKeys,
            "This document store cannot declare a foreign key to a table it does not own.");

        await useConfigurationAsync(_externalConfiguration);
        await theFixture.InsertExternalRowsAsync(ExternalTableName, 1, 2);

        var invoice = new ComplianceFkInvoice { Id = Guid.NewGuid(), CustomerCode = 404 };
        await shouldBeRefusedAsync(session =>
        {
            session.Insert(invoice);
            return Task.CompletedTask;
        });

        (await loadAsync<ComplianceFkInvoice>(invoice.Id)).ShouldBeNull();
    }
}
