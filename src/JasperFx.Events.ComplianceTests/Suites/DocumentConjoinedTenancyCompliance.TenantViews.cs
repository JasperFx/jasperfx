using System;
using System.Linq;
using System.Threading.Tasks;
using JasperFx.Events.Documents;
using Shouldly;
using Xunit;

namespace JasperFx.Events.ComplianceTests;

// jasperfx#1502: what one session shows through its ForTenant() views before it commits. Lifted from Marten's
// DocumentDbTests.Bugs.Bug_4801_identity_map_cross_tenant_load and Bug_4956_for_tenant_conjoined_isolation, which stayed
// local because no shared fact read through a tenant scope. The scope IDocumentWriteOperations.ForTenant returns
// already reads (IDocumentWriteOperations derives from IDocumentReadOperations), so these need no new contract member.
//
// Every fact reuses one id across tenants, for the reason the suite's remarks give: a cache keyed by id alone passes
// every fact that uses distinct ids.
public abstract partial class DocumentConjoinedTenancyCompliance<TFixture>
{
    private void SkipUnlessTenantScopedReadsAreSupported()
    {
        SkipUnlessTenantScopedWritesAreSupported();

        Assert.SkipUnless(theFixture.SupportsTenantScopedReads,
            "This store does not read through IDocumentWriteOperations.ForTenant scopes (jasperfx#1502).");
    }

    private void SkipUnlessTenantViewIdentityMapsAreSupported()
    {
        SkipUnlessTenantScopedReadsAreSupported();

        Assert.SkipUnless(theFixture.SupportsIdentityMapSessions, "This store does not implement IdentitySession.");
    }

    /// <summary>
    /// Loads and queries through a tenant scope answer the scope's tenant, not the session's.
    /// </summary>
    /// <remarks>
    /// Marten's <c>load_across_tenants_via_for_tenant_dirty_tracking</c> and <c>..._identity_only</c>, on a
    /// lightweight session. The session belongs to a third tenant holding nothing, so a scope that quietly read as
    /// the session's own tenant answers null rather than a plausible document.
    /// </remarks>
    [Fact]
    public async Task reads_through_a_tenant_scope_answer_that_tenants_documents()
    {
        SkipUnlessTenantScopedReadsAreSupported();

        var shared = await ArrangeSharedWidgetAsync();

        await using var session = LightweightSession(TenantC);

        (await session.LoadAsync<ComplianceWidget>(shared, Cancellation)).ShouldBeNull();

        var a = session.ForTenant(TenantA);
        var b = session.ForTenant(TenantB);

        (await a.LoadAsync<ComplianceWidget>(shared, Cancellation)).ShouldNotBeNull().Color.ShouldBe(TenantA);
        (await b.LoadAsync<ComplianceWidget>(shared, Cancellation)).ShouldNotBeNull().Color.ShouldBe(TenantB);

        (await a.Query<ComplianceWidget>().ToListAsync(Cancellation)).ShouldAllBe(x => x.Color == TenantA);
        (await a.Query<ComplianceWidget>().CountAsync(Cancellation)).ShouldBe(2);
        (await b.Query<ComplianceWidget>().ToListAsync(Cancellation)).ShouldHaveSingleItem().Color.ShouldBe(TenantB);
    }

    /// <summary>
    /// The version a session tracks for a document is per tenant: loading the same id through another tenant's view
    /// does not change what the first tenant's write is guarded on.
    /// </summary>
    /// <remarks>
    /// Marten's <c>optimistic_concurrency_version_tracking_is_tenant_scoped</c>. Two independent inserts leave the
    /// shared id at a different version in each tenant. A session-wide tracker keyed by id records B's version over
    /// A's, so A's write asserts B's version and fails with a <see cref="JasperFx.ConcurrencyException" /> over a
    /// write that conflicts with nothing.
    /// </remarks>
    [Fact]
    public async Task version_tracking_is_per_tenant_across_the_views_of_one_session()
    {
        SkipUnlessTenantScopedReadsAreSupported();

        Assert.SkipUnless(theFixture.SupportsOptimisticConcurrency,
            "This store does not implement Guid optimistic concurrency (jasperfx#819).");

        var shared = Guid.NewGuid();

        await PersistForAsync(TenantA, new ComplianceShipment { Id = shared, Supplier = TenantA, Status = "new" });
        await PersistForAsync(TenantB, new ComplianceShipment { Id = shared, Supplier = TenantB, Status = "new" });

        await using (var session = LightweightSession(TenantA))
        {
            var ours = (await session.ForTenant(TenantA).LoadAsync<ComplianceShipment>(shared, Cancellation))
                .ShouldNotBeNull();
            (await session.ForTenant(TenantB).LoadAsync<ComplianceShipment>(shared, Cancellation))
                .ShouldNotBeNull().Supplier.ShouldBe(TenantB);

            ours.Status = "updated";
            session.ForTenant(TenantA).Update(ours);

            await Should.NotThrowAsync(() => session.SaveChangesAsync(Cancellation));
        }

        await using (var a = QuerySession(TenantA))
        {
            (await a.LoadAsync<ComplianceShipment>(shared, Cancellation)).ShouldNotBeNull().Status.ShouldBe("updated");
        }

        await using var read = QuerySession(TenantB);
        (await read.LoadAsync<ComplianceShipment>(shared, Cancellation)).ShouldNotBeNull().Status.ShouldBe("new");
    }

    /// <summary>
    /// Each tenant view of an identity-map session keeps its own identity map: one instance per (tenant, id), and a
    /// write or delete through one view leaves another view's instance alone.
    /// </summary>
    /// <remarks>
    /// Marten's <c>store_across_tenants_does_not_overwrite_other_tenant_cache</c> and
    /// <c>delete_via_for_tenant_ejects_only_that_tenants_cache</c>, with the same-instance checks that make the
    /// map's key visible.
    /// <para>
    /// The writes go through the instance each view handed back. Storing a <em>different</em> instance under an id a
    /// map already holds is refused by Marten, Polecat and Fisher on purpose (weasel#740), so that is its own fact,
    /// <see cref="storing_a_different_instance_through_a_tenant_view_leaves_other_views_alone" />, where the refusal
    /// is an accepted outcome (jasperfx#1502 follow-up).
    /// </para>
    /// </remarks>
    [Fact]
    public async Task each_tenant_view_keeps_its_own_identity_map()
    {
        SkipUnlessTenantViewIdentityMapsAreSupported();

        var shared = await ArrangeSharedWidgetAsync();

        await using var session = theFixture.IdentitySession();

        var a = (await session.ForTenant(TenantA).LoadAsync<ComplianceWidget>(shared, Cancellation)).ShouldNotBeNull();
        var b = (await session.ForTenant(TenantB).LoadAsync<ComplianceWidget>(shared, Cancellation)).ShouldNotBeNull();

        a.Color.ShouldBe(TenantA);
        b.Color.ShouldBe(TenantB);
        b.ShouldNotBeSameAs(a);

        (await session.ForTenant(TenantA).LoadAsync<ComplianceWidget>(shared, Cancellation)).ShouldBeSameAs(a);
        (await session.ForTenant(TenantB).LoadAsync<ComplianceWidget>(shared, Cancellation)).ShouldBeSameAs(b);

        // A Store through B's view keeps B's instance and leaves A's alone.
        b.Name = "Stored";
        session.ForTenant(TenantB).Store(b);

        (await session.ForTenant(TenantA).LoadAsync<ComplianceWidget>(shared, Cancellation)).ShouldBeSameAs(a);
        (await session.ForTenant(TenantB).LoadAsync<ComplianceWidget>(shared, Cancellation)).ShouldBeSameAs(b);

        // A Delete through A's view ejects A's instance only.
        session.ForTenant(TenantA).Delete(a);

        (await session.ForTenant(TenantB).LoadAsync<ComplianceWidget>(shared, Cancellation)).ShouldBeSameAs(b);
    }

    /// <summary>
    /// Storing a different instance, under an id another tenant view's identity map also holds, touches only the
    /// view it went through: it either replaces that view's instance or is refused, and the other view keeps its own.
    /// </summary>
    /// <remarks>
    /// Split out of <see cref="each_tenant_view_keeps_its_own_identity_map" /> (Q14, decided 2026-12-27: allow the
    /// throw). Marten, Polecat and Fisher refuse a second instance under a mapped id with an
    /// <see cref="InvalidOperationException" /> (weasel#740, "Store the instance the session handed you, or call
    /// Eject"); a store that replaces the mapped instance instead must replace only the view's own.
    /// </remarks>
    [Fact]
    public async Task storing_a_different_instance_through_a_tenant_view_leaves_other_views_alone()
    {
        SkipUnlessTenantViewIdentityMapsAreSupported();

        var shared = await ArrangeSharedWidgetAsync();

        await using var session = theFixture.IdentitySession();

        var a = (await session.ForTenant(TenantA).LoadAsync<ComplianceWidget>(shared, Cancellation)).ShouldNotBeNull();
        var b = (await session.ForTenant(TenantB).LoadAsync<ComplianceWidget>(shared, Cancellation)).ShouldNotBeNull();

        var replacement = new ComplianceWidget { Id = shared, Name = "Replaced", Color = TenantB, Weight = 20 };
        var refusal = Record.Exception(() => session.ForTenant(TenantB).Store(replacement));

        if (refusal != null)
        {
            refusal.ShouldBeAssignableTo<InvalidOperationException>(
                "a store may refuse a second instance under a mapped id, but with an InvalidOperationException");
        }

        // Accepted or refused, A's view keeps A's instance.
        (await session.ForTenant(TenantA).LoadAsync<ComplianceWidget>(shared, Cancellation)).ShouldBeSameAs(a);

        // B's view holds the replacement if the store took it, and its own instance if it refused it.
        (await session.ForTenant(TenantB).LoadAsync<ComplianceWidget>(shared, Cancellation))
            .ShouldBeSameAs(refusal == null ? replacement : b);
    }

    /// <summary>
    /// Storing a new instance through a tenant view whose identity map does not hold the id yet leaves another view's
    /// cached instance of that id alone.
    /// </summary>
    /// <remarks>
    /// Marten's <c>Bug_4801_identity_map_cross_tenant_load.store_across_tenants_does_not_overwrite_other_tenant_cache</c>
    /// (jasperfx#1562), #4801's own shape: a <c>Store</c> through one tenant clobbering another tenant's entry in a map
    /// keyed by id alone. The facts above store again only through a view that already holds the id, where Marten,
    /// Polecat and Fisher refuse a second instance; here the storing view has never seen the id, so every store accepts
    /// it. Marten's copy runs on a dirty-tracked session, so the fact runs on that kind too where the store has one.
    /// Only tenant A holds the id in the database, as in Marten's copy.
    /// </remarks>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task storing_a_new_instance_through_a_tenant_view_leaves_another_views_cached_copy_alone(
        bool dirtyTracked)
    {
        SkipUnlessTenantViewIdentityMapsAreSupported();
        if (dirtyTracked)
        {
            Assert.SkipUnless(theFixture.SupportsDirtyTrackedSessions,
                "This store does not implement DirtyTrackedSession.");
        }

        var shared = Guid.NewGuid();
        await PersistForAsync(TenantA,
            new ComplianceWidget { Id = shared, Name = "Shared", Color = TenantA, Weight = 1 });

        await using var session = dirtyTracked ? theFixture.DirtyTrackedSession() : theFixture.IdentitySession();

        // Cache tenant A's instance in A's view
        var a = (await session.ForTenant(TenantA).LoadAsync<ComplianceWidget>(shared, Cancellation)).ShouldNotBeNull();
        a.Color.ShouldBe(TenantA);

        // Storing a new instance for the same id through B's view, which has never loaded it, must not clobber A's
        var b = new ComplianceWidget { Id = shared, Name = "Shared", Color = TenantB, Weight = 10 };
        session.ForTenant(TenantB).Store(b);

        var stillA = (await session.ForTenant(TenantA).LoadAsync<ComplianceWidget>(shared, Cancellation))
            .ShouldNotBeNull();
        stillA.Color.ShouldBe(TenantA);
        stillA.ShouldBeSameAs(a);

        (await session.ForTenant(TenantB).LoadAsync<ComplianceWidget>(shared, Cancellation)).ShouldBeSameAs(b);
    }

    /// <summary>
    /// A document stored through a tenant view of an identity-map session is visible, before the commit, through
    /// that view only.
    /// </summary>
    /// <remarks>
    /// Marten's <c>base_session_cannot_see_other_tenants_pending_conjoined_write</c> and
    /// <c>same_tenant_view_sees_its_own_pending_conjoined_write</c>. A conjoined id is a different document in each
    /// tenant, so another tenant's view, and the session itself under its own tenant, answer what the database
    /// would: nothing.
    /// </remarks>
    [Fact]
    public async Task a_pending_write_is_visible_only_through_its_own_tenant_view()
    {
        SkipUnlessTenantViewIdentityMapsAreSupported();

        await using var session = theFixture.IdentitySession();

        var pending = new ComplianceWidget { Id = Guid.NewGuid(), Name = "Pending", Color = TenantA, Weight = 1 };
        session.ForTenant(TenantA).Store(pending);

        (await session.ForTenant(TenantA).LoadAsync<ComplianceWidget>(pending.Id, Cancellation)).ShouldBeSameAs(pending);
        (await session.ForTenant(TenantB).LoadAsync<ComplianceWidget>(pending.Id, Cancellation)).ShouldBeNull();
        (await session.LoadAsync<ComplianceWidget>(pending.Id, Cancellation)).ShouldBeNull();
    }

    /// <summary>
    /// A tenant view whose tenant is the session's own shares the session's identity map, in both directions,
    /// for loaded documents and for pending writes.
    /// </summary>
    /// <remarks>
    /// Marten's <c>for_tenant_matching_the_sessions_own_tenant_shares_the_identity_map</c> and
    /// <c>for_tenant_matching_base_tenant_shares_pending_writes_both_directions</c>. The session hook opens the
    /// default tenant's session, so that is the tenant the view names.
    /// </remarks>
    [Fact]
    public async Task a_tenant_view_of_the_sessions_own_tenant_shares_its_identity_map()
    {
        SkipUnlessTenantViewIdentityMapsAreSupported();

        var persisted = new ComplianceWidget
        {
            Id = Guid.NewGuid(), Name = "Persisted", Color = StorageConstants.DefaultTenantId, Weight = 1
        };
        await PersistForAsync(StorageConstants.DefaultTenantId, persisted);

        await using var session = theFixture.IdentitySession();
        var own = session.ForTenant(StorageConstants.DefaultTenantId);

        var direct = (await session.LoadAsync<ComplianceWidget>(persisted.Id, Cancellation)).ShouldNotBeNull();
        (await own.LoadAsync<ComplianceWidget>(persisted.Id, Cancellation)).ShouldBeSameAs(direct);

        var viaView = new ComplianceWidget { Id = Guid.NewGuid(), Name = "ViaView", Weight = 2 };
        own.Store(viaView);
        (await session.LoadAsync<ComplianceWidget>(viaView.Id, Cancellation)).ShouldBeSameAs(viaView);

        var viaSession = new ComplianceWidget { Id = Guid.NewGuid(), Name = "ViaSession", Weight = 3 };
        session.Store(viaSession);
        (await own.LoadAsync<ComplianceWidget>(viaSession.Id, Cancellation)).ShouldBeSameAs(viaSession);
    }
}
