using System;
using System.Collections.Generic;

namespace JasperFx.Events.ComplianceTests;

/// <summary>
/// Store-neutral description of the document store configuration a document compliance suite needs.
/// A suite fills one of these in; the fixture replays it against its own store.
/// </summary>
/// <remarks>
/// <para>
/// Far thinner than <see cref="ComplianceStoreConfig" />, and that is the point rather than an
/// oversight. The document contract (jasperfx#647) is eight operations, so a suite needs nothing but
/// a schema to live in, the document types it will exercise, and the strong-typed identifiers those
/// documents are keyed by. Still no registrar interface: unlike the event side, every one of those is
/// expressible as a <see cref="Type" /> the fixture replays against its own options.
/// </para>
/// <para>
/// Being thin is not the same as being silent, though, and jasperfx#672 is what drew the line. Every
/// precondition a suite has on the store must be expressible here, because a precondition the config
/// cannot carry becomes one the suite never states and each fixture has to guess — at which point a
/// store that implements the contract correctly still fails. <see cref="StreamIdentity" /> was the
/// first of those to surface, and it surfaced as soon as the document config had to describe
/// anything about the event store.
/// </para>
/// </remarks>
public sealed partial class DocumentComplianceConfig
{
    /// <summary>
    /// Optional schema/namespace override. When null the fixture picks its own.
    /// </summary>
    public string? SchemaName { get; set; }

    /// <summary>
    /// The stream identity style the suite needs. Null leaves the store on its own default, which is
    /// <see cref="Events.StreamIdentity.AsGuid" /> in every current store.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A plain property rather than anything cleverer, matching
    /// <see cref="ComplianceStoreConfig.StreamIdentity" />: the value is the shared
    /// <see cref="Events.StreamIdentity" /> enum, but the options object it hangs off is the store's
    /// own event graph, and the fixture is already the place that knows which.
    /// </para>
    /// <para>
    /// It is here because a suite that appends by stream <em>key</em> has an undeclared precondition
    /// otherwise, and a correctly-implemented store then fails it. That is a bug in the suite by
    /// definition — the whole point of a shared compliance library is that implementing the contract
    /// is sufficient to pass. See <see href="https://github.com/JasperFx/jasperfx/issues/672" />:
    /// <see cref="DocumentSessionEventsCompliance{TFixture}" /> appends by string key throughout, so
    /// three of its five facts failed on every store defaulting to Guid identity, with an error
    /// naming stream identity but not the suite's requirement.
    /// </para>
    /// <para>
    /// A fixture must replay this, exactly as it replays <see cref="ValueTypes" />. Ignoring it does
    /// not make the affected suites skip — they fail.
    /// </para>
    /// </remarks>
    public StreamIdentity? StreamIdentity { get; set; }

    /// <summary>
    /// The document types the suite will store, query and delete. Stores that create document
    /// storage on demand may ignore this; stores that need to be told up front use it.
    /// </summary>
    public List<Type> DocumentTypes { get; } = new();

    public DocumentComplianceConfig AddDocumentType<T>() where T : notnull
    {
        DocumentTypes.Add(typeof(T));
        return this;
    }

    /// <summary>
    /// Document types the suite asked the store to slice by tenant within one database — conjoined
    /// document tenancy, where every row carries a tenant id and every read is scoped to one
    /// (jasperfx#898).
    /// </summary>
    /// <remarks>
    /// <para>
    /// The document mirror of <see cref="ComplianceStoreConfig.ConjoinedEventTenancy" />, and a
    /// <em>per-type</em> list rather than a store-wide flag, because that is what the stores actually
    /// spell: all three say <c>Schema.For&lt;T&gt;().MultiTenanted()</c> on their own options object,
    /// one document type at a time. A store-wide default exists on some of them
    /// (<c>Policies.AllDocumentsAreMultiTenanted()</c>) but not on all, and a suite that asked for the
    /// store-wide form could not hold a single-tenanted document alongside a conjoined one — which
    /// <see cref="DocumentConjoinedTenancyCompliance{TFixture}" /> needs, since the sharpest fact in
    /// it is that a shared id lands in two rows rather than one.
    /// </para>
    /// <para>
    /// Ignoring this does not make the suite skip; gate it with
    /// <see cref="DocumentStorageComplianceFixture.SupportsConjoinedDocuments" /> instead. A fixture
    /// that flips the gate and drops the replay fails every fact for a wiring reason — the jasperfx#672
    /// rule — and worse, the <em>isolation</em> facts would fail rather than pass, since a
    /// single-tenanted store folds both tenants' writes into one row.
    /// </para>
    /// </remarks>
    public List<Type> ConjoinedDocuments { get; } = new();

    /// <inheritdoc cref="ConjoinedDocuments" />
    public DocumentComplianceConfig Conjoined<T>() where T : notnull
    {
        ConjoinedDocuments.Add(typeof(T));
        return this;
    }

    /// <summary>
    /// Document types the suite asked the store to soft-delete — <c>Schema.For&lt;T&gt;().SoftDeleted()</c>
    /// on every store (jasperfx#870).
    /// </summary>
    /// <remarks>
    /// <para>
    /// Soft deletes remain outside the <em>session</em> contract — the README's out-of-scope list is
    /// unchanged. This exists for <see cref="DocumentStoreDiagnosticsCompliance{TFixture}" />, because
    /// jasperfx#870 made "a diagnostic read excludes soft-deleted rows unless asked" part of
    /// <c>IDocumentStoreDiagnostics</c>, and a behavior over soft-deleted rows cannot be tested without a
    /// way to ask for them.
    /// </para>
    /// <para>
    /// Ignoring this does not make the soft-delete facts skip — gate them with
    /// <see cref="DocumentStorageComplianceFixture.SupportsSoftDeletedDocuments" />. A fixture that flips
    /// the gate and drops the replay hard-deletes the rows, and every soft-delete fact fails.
    /// </para>
    /// </remarks>
    public List<Type> SoftDeletedDocuments { get; } = new();

    /// <inheritdoc cref="SoftDeletedDocuments" />
    public DocumentComplianceConfig SoftDeleted<T>() where T : notnull
    {
        SoftDeletedDocuments.Add(typeof(T));
        return this;
    }

    /// <summary>
    /// Sub-classes the suite asked the store to keep in their root's table — a document hierarchy,
    /// <c>Schema.For&lt;TRoot&gt;().AddSubClass&lt;TSubClass&gt;()</c> on every store (jasperfx#870).
    /// </summary>
    /// <remarks>
    /// Here for the same reason as <see cref="SoftDeletedDocuments" />: jasperfx#870 defined a diagnostic
    /// read as filtered to the requested type, which only means something once a table holds more than
    /// one type. Gate with <see cref="DocumentStorageComplianceFixture.SupportsDocumentHierarchies" />;
    /// a fixture that drops the replay gives each sub-class its own table, and the hierarchy facts fail.
    /// </remarks>
    public List<DocumentSubClassDeclaration> SubClasses { get; } = new();

    /// <inheritdoc cref="SubClasses" />
    public DocumentComplianceConfig AddSubClass<TRoot, TSubClass>()
        where TRoot : notnull
        where TSubClass : TRoot
    {
        SubClasses.Add(new DocumentSubClassDeclaration(typeof(TRoot), typeof(TSubClass)));
        return this;
    }

    /// <summary>
    /// Vector indexes the suite needs declared, for the search suites (jasperfx#842).
    /// </summary>
    /// <remarks>
    /// <para>
    /// A vector search cannot be made to work by implementing the contract alone: it reads a
    /// DECLARED index, and every store spells that declaration on its own options object
    /// (<c>Schema.For&lt;T&gt;().VectorIndex(...)</c>, <c>StoreOptions.VectorIndex&lt;T&gt;(...)</c>).
    /// So by the jasperfx#672 rule this has to come through the config: a precondition the config
    /// cannot carry is one each fixture has to guess at, and a store that implements
    /// <see cref="Vectors.IDocumentSearchOperations" /> correctly would still fail.
    /// </para>
    /// <para>
    /// ⚠️ <b>The distance is part of the declaration and the suite depends on it.</b> An index
    /// declared for one metric does not answer another one well — on pgvector a mismatched operator
    /// class makes the index silently unused — so a fixture replaying this must carry the metric
    /// across, not just the member and the dimensions.
    /// </para>
    /// <para>
    /// Ignoring this does not make the search suites skip; gate them with
    /// <see cref="DocumentStorageComplianceFixture.SupportsVectorSearch" /> instead.
    /// </para>
    /// </remarks>
    public List<VectorIndexDeclaration> VectorIndexes { get; } = new();

    /// <inheritdoc cref="VectorIndexes" />
    public DocumentComplianceConfig AddVectorIndex<T>(
        string memberName,
        int dimensions,
        Vectors.DistanceFunction distance = Vectors.DistanceFunction.Cosine) where T : notnull
    {
        VectorIndexes.Add(new VectorIndexDeclaration(typeof(T), memberName, dimensions, distance));
        return this;
    }

    /// <summary>
    /// Full-text indexes the suite needs declared, for the text leg of a hybrid search.
    /// </summary>
    /// <remarks>
    /// Here for the same reason as <see cref="VectorIndexes" />, and with one extra caveat: what a
    /// store does with the declared members genuinely differs — Postgres builds a <c>tsvector</c>,
    /// SQLite an FTS5 table, SQL Server a full-text catalogue — so the suites hold the RANKING
    /// CONTRACT (a document containing the terms outranks one that does not) rather than any
    /// particular tokenizer's idea of a match. Stemming, stop words and weighting stay product
    /// concerns.
    /// </remarks>
    public List<FullTextIndexDeclaration> FullTextIndexes { get; } = new();

    /// <inheritdoc cref="FullTextIndexes" />
    public DocumentComplianceConfig AddFullTextIndex<T>(params string[] memberNames) where T : notnull
    {
        FullTextIndexes.Add(new FullTextIndexDeclaration(typeof(T), memberNames));
        return this;
    }

    /// <summary>
    /// Plain computed indexes on one member, the kind every store declares with <c>Index(x => x.Member)</c> or
    /// <c>UniqueIndex(...)</c> on its document mapping (jasperfx#1319).
    /// </summary>
    /// <remarks>
    /// Here because <see cref="DocumentIndexUsageCompliance{TFixture}" /> has to find a declared index in what
    /// <see cref="IDocumentStoreDiagnostics.DescribeIndexUsageAsync" /> reports, and only the config can say what
    /// was declared. A store enrolled in that suite replays each declaration on its own mapping; every other suite
    /// leaves this empty, so a store not enrolled can ignore it.
    /// </remarks>
    public List<DocumentIndexDeclaration> Indexes { get; } = new();

    /// <inheritdoc cref="Indexes" />
    public DocumentComplianceConfig AddIndex<T>(string memberName, bool isUnique = false) where T : notnull
    {
        Indexes.Add(new DocumentIndexDeclaration(typeof(T), memberName, isUnique));
        return this;
    }

    /// <summary>
    /// Strong-typed identifier wrappers used as document identities in this configuration.
    /// </summary>
    /// <remarks>
    /// Needed by <see cref="Documents.IDocumentReadOperations.LoadAsync{T}(object,System.Threading.CancellationToken)" />,
    /// which is the only member of the document contract whose behavior depends on store
    /// configuration the contract itself does not carry. Every Critter Stack store spells the
    /// registration <c>StoreOptions.RegisterValueType(Type)</c>, so a fixture replays this with a
    /// loop; stores that discover value types automatically can ignore it.
    /// </remarks>
    public List<Type> ValueTypes { get; } = new();

    public DocumentComplianceConfig RegisterValueType<TValue>() where TValue : notnull
    {
        ValueTypes.Add(typeof(TValue));
        return this;
    }

    /// <summary>
    /// Event types the suite will append through a session's <c>Events</c> accessor.
    /// </summary>
    /// <remarks>
    /// Only <see cref="DocumentSessionEventsCompliance{TFixture}" /> populates this, and only stores
    /// that are event stores enroll in that suite — so a fixture for a document-only store can
    /// ignore it entirely. It is here rather than on <see cref="ComplianceStoreConfig" /> because
    /// jasperfx#669 is precisely the seam where the two halves meet: the accessor is reached from a
    /// <em>document</em> session, so it has to be exercised by a document fixture.
    /// </remarks>
    public List<Type> EventTypes { get; } = new();

    public DocumentComplianceConfig AddEventType<T>() where T : notnull
    {
        EventTypes.Add(typeof(T));
        return this;
    }

    /// <summary>
    /// Post-commit listeners the store must invoke — <see cref="Documents.IDocumentCommitListener" />
    /// (jasperfx#679).
    /// </summary>
    /// <remarks>
    /// <para>
    /// The one config member that is not a <see cref="Type" />, and it has to be: a listener is
    /// registered as an <em>instance</em> on every product (<c>StoreOptions.Listeners</c> on all
    /// three), and the suite has to hold the same instance it registered in order to read back what
    /// the store handed it. Nothing else in the document compliance surface needs that, which is why
    /// this is the first departure from the "everything is a Type the fixture replays" rule.
    /// </para>
    /// <para>
    /// It also has to exist at all, rather than the suite registering a listener through a session
    /// it was handed. Registration happens when the store is <em>built</em> — before any session
    /// exists — so without a slot here the suite for jasperfx#679 is not merely awkward to write, it
    /// is unwritable. That is the jasperfx#672 rule restated: a precondition the config cannot carry
    /// is one each fixture has to guess at.
    /// </para>
    /// <para>
    /// A fixture replays this by adapting each entry onto its own listener type and adding it to
    /// <c>StoreOptions.Listeners</c>. Ignoring it does not make
    /// <c>DocumentCommitListenerCompliance</c> skip — every fact in it fails, because a listener
    /// that was never registered never fires, which is indistinguishable from a store that does not
    /// implement the contract.
    /// </para>
    /// </remarks>
    public List<Documents.IDocumentCommitListener> CommitListeners { get; } = new();

    public DocumentComplianceConfig AddCommitListener(Documents.IDocumentCommitListener listener)
    {
        CommitListeners.Add(listener);
        return this;
    }

    /// <summary>
    /// Document types the suite asked the store to guard with <see cref="Guid" /> optimistic
    /// concurrency, declared through the store's own configuration rather than through a marker
    /// interface (jasperfx#819).
    /// </summary>
    /// <remarks>
    /// <para>
    /// A <see cref="Type" /> list a fixture replays, exactly as <see cref="DocumentTypes" /> and
    /// <see cref="ValueTypes" /> are. All three stores spell the replay identically —
    /// <c>StoreOptions.Schema.For&lt;T&gt;().UseOptimisticConcurrency(true)</c> — but on their own
    /// options object rather than on anything shared, which is why it has to come through here.
    /// </para>
    /// <para>
    /// It exists because the marker interface is not a complete answer on its own: the stores
    /// disagree about whether <c>IVersioned</c> is itself the opt-in or merely supplies the member to
    /// guard on. A suite that declared only the marker would be testing that disagreement rather than
    /// the concurrency behavior, which is a suite bug by the jasperfx#672 rule — implementing the
    /// contract has to be sufficient to pass.
    /// </para>
    /// <para>
    /// Ignoring this does not make <c>GuidOptimisticConcurrencyCompliance</c> skip. On a store where
    /// the marker alone is not the opt-in, every guard fact fails; on a store where it is, they pass
    /// and nothing announces that the config was dropped — which is the worse of the two outcomes and
    /// the reason it is stated here rather than left to each fixture.
    /// </para>
    /// </remarks>
    public List<Type> OptimisticConcurrencyTypes { get; } = new();

    /// <inheritdoc cref="OptimisticConcurrencyTypes" />
    public DocumentComplianceConfig UseOptimisticConcurrency<T>() where T : notnull
    {
        OptimisticConcurrencyTypes.Add(typeof(T));
        return this;
    }

    /// <summary>
    /// Document types the suite asked the store to give numeric revisions <em>through the store's own
    /// configuration</em> — <c>Schema.For&lt;T&gt;().UseNumericRevisions()</c> — rather than through
    /// the <see cref="IRevisioned" /> marker (jasperfx#819 §2).
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>No suite populates this yet, and the reason is worth recording</b> rather than leaving for
    /// the next person to rediscover. jasperfx#819 §2 proposed running
    /// <see cref="NumericRevisionCompliance{TFixture}" />'s nine facts a second time against a type
    /// that declared itself this way, on the argument that both routes are documented as equivalent
    /// and fisher#228 is what happens when only one works. Written and run against Fisher, seven of
    /// the nine failed — and not because of a store bug.
    /// </para>
    /// <para>
    /// <b>The declared route has no document member.</b> Fisher's own DSL test says it outright: "no
    /// <c>IRevisioned</c> member to project onto, so the value lives only in the column". Marten is the
    /// same shape — projecting a revision onto a member takes the marker interface or an explicit
    /// <c>Metadata.Revision.MapTo(...)</c>. Every one of the nine facts works by setting the
    /// document's revision before <see cref="Documents.IDocumentWriteOperations.Store{T}" /> and
    /// reading it back off a load, so with no member the suite can neither name a revision nor observe
    /// one. §2 is therefore <em>not</em> Tier 1: it needs the mapped-member seam that §3 deliberately
    /// deferred, and on Fisher there would be nothing to bind that seam to — so the suite could never
    /// run on the store whose bug motivated it.
    /// </para>
    /// <para>
    /// This member is kept because it is the half of the declaration a <see cref="Type" /> alone
    /// <em>can</em> carry, and a fixture replaying it costs nothing. What a suite would additionally
    /// need is a way to say which member is the revision, which is a decision rather than an
    /// omission.
    /// </para>
    /// </remarks>
    public List<Type> NumericRevisionTypes { get; } = new();

    /// <inheritdoc cref="NumericRevisionTypes" />
    public DocumentComplianceConfig UseNumericRevisions<T>() where T : notnull
    {
        NumericRevisionTypes.Add(typeof(T));
        return this;
    }

    /// <summary>
    /// Document members a suite asked the store to treat as the concurrency version, named through
    /// the store's own metadata mapping — Marten's and Polecat's
    /// <c>Schema.For&lt;T&gt;().Metadata(m =&gt; m.Version.MapTo(x =&gt; x.Member))</c> — rather than
    /// through a marker interface (polecat#720).
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>This is the decision <see cref="NumericRevisionTypes" /> left open.</b> Those remarks record
    /// that jasperfx#819 §2 could not become a suite because "the declared route has no document
    /// member… what a suite would additionally need is a way to say which member is the revision,
    /// which is a decision rather than an omission." This is that seam, and the member's own CLR type
    /// settles which kind of concurrency is being named: <see cref="Guid" /> is the optimistic guard,
    /// <see cref="int" /> and <see cref="long" /> are revisions.
    /// </para>
    /// <para>
    /// A member <em>name</em> rather than an expression, matching
    /// <see cref="FullTextIndexDeclaration" />: each store spells the mapping with its own
    /// expression type, so the fixture builds the lambda and the suite stays store-neutral.
    /// </para>
    /// <para>
    /// Gated by <see cref="DocumentStorageComplianceFixture.SupportsMappedConcurrencyMember" />, which
    /// defaults false. A fixture that drops this declaration therefore skips the facts rather than
    /// failing them — the opposite of <see cref="OptimisticConcurrencyTypes" />, and deliberately so:
    /// there, every store under test already had the behavior and a dropped declaration meant a
    /// mis-wired fixture; here the mapped route is a capability a store may simply not offer.
    /// </para>
    /// </remarks>
    public List<MappedVersionDeclaration> MappedVersionMembers { get; } = new();

    /// <inheritdoc cref="MappedVersionMembers" />
    /// <param name="memberName">
    /// The document member the version column is mapped onto. Its CLR type names the mode.
    /// </param>
    public DocumentComplianceConfig MapVersionTo<T>(string memberName) where T : notnull
    {
        MappedVersionMembers.Add(new MappedVersionDeclaration(typeof(T), memberName));
        return this;
    }

    /// <summary>
    /// Document metadata columns a suite asked the store to map onto document members — Marten's and Polecat's
    /// <c>Schema.For&lt;T&gt;().Metadata(m =&gt; m.CorrelationId.MapTo(x =&gt; x.Member))</c> — rather than reach the
    /// document through a marker interface (jasperfx#1488).
    /// </summary>
    /// <remarks>
    /// A member <em>name</em>, as with <see cref="MapVersionTo{T}" />: each store spells the mapping with its own
    /// expression type. Mapping a column also turns it on for the type. Gated by
    /// <see cref="DocumentStorageComplianceFixture.SupportsMappedMetadataMembers" />, which defaults false, so a fixture
    /// that does not replay this skips the mapped-member facts rather than failing them.
    /// </remarks>
    public List<MappedMetadataDeclaration> MappedMetadataMembers { get; } = new();

    /// <inheritdoc cref="MappedMetadataMembers" />
    public DocumentComplianceConfig MapMetadataTo<T>(ComplianceMetadataColumn column, string memberName)
        where T : notnull
    {
        MappedMetadataMembers.Add(new MappedMetadataDeclaration(typeof(T), column, memberName));
        return this;
    }

    /// <summary>
    /// Document types a suite needs a created timestamp recorded for — Marten's <c>Metadata.CreatedAt.Enabled</c>,
    /// which is off by default there (jasperfx#1488).
    /// </summary>
    /// <remarks>
    /// A store that records the created timestamp for every type can ignore this. A fixture that drops it on a store
    /// where it is opt-in makes the created facts skip, not fail: they skip when
    /// <see cref="JasperFx.Documents.StoredDocument.Created" /> comes back empty.
    /// </remarks>
    public List<Type> CreatedTimestampTypes { get; } = new();

    /// <inheritdoc cref="CreatedTimestampTypes" />
    public DocumentComplianceConfig TrackCreatedTimestamps<T>() where T : notnull
    {
        CreatedTimestampTypes.Add(typeof(T));
        return this;
    }
}

/// <summary>
/// One document member a suite needs mapped as the concurrency version. See
/// <see cref="DocumentComplianceConfig.MappedVersionMembers" />.
/// </summary>
/// <param name="DocumentType">The document the mapping is declared on.</param>
/// <param name="MemberName">The member the version column is mapped onto.</param>
public sealed record MappedVersionDeclaration(Type DocumentType, string MemberName);

/// <summary>
/// One vector index a suite needs declared. See <see cref="DocumentComplianceConfig.VectorIndexes" />.
/// </summary>
/// <param name="DocumentType">The document the index is declared on.</param>
/// <param name="MemberName">The vector member's name, which a fixture turns into its own expression.</param>
/// <param name="Dimensions">The vector length. Part of the column type on every store.</param>
/// <param name="Distance">The metric the index is built for. See the remarks on VectorIndexes.</param>
public sealed record VectorIndexDeclaration(
    Type DocumentType,
    string MemberName,
    int Dimensions,
    Vectors.DistanceFunction Distance);

/// <summary>
/// One sub-class a suite needs stored in its root's table. See
/// <see cref="DocumentComplianceConfig.SubClasses" />.
/// </summary>
public sealed record DocumentSubClassDeclaration(Type Root, Type SubClass);

/// <summary>
/// One full-text index a suite needs declared. See
/// <see cref="DocumentComplianceConfig.FullTextIndexes" />.
/// </summary>
public sealed record FullTextIndexDeclaration(Type DocumentType, string[] MemberNames);

/// <summary>
/// One computed index on a single member a suite needs declared. See <see cref="DocumentComplianceConfig.Indexes" />.
/// </summary>
/// <param name="DocumentType">The document type whose table carries the index.</param>
/// <param name="MemberName">The C# member the index is computed on.</param>
/// <param name="IsUnique">Whether the index is declared unique.</param>
public sealed record DocumentIndexDeclaration(Type DocumentType, string MemberName, bool IsUnique);
