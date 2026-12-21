using System;
using System.Threading.Tasks;
using JasperFx.Events.Projections;
using Shouldly;
using Xunit;

namespace JasperFx.Events.ComplianceTests;

#region Projection validation events and projections

public record ValidationTallied(Guid TowerId, string DepartmentId);

public class ValidationNote
{
    public Guid Id { get; set; }
}

/// <summary>Marten's <c>PriorMarkTallyProjection</c>: a single-stream projection, optionally version-bumped onto the prior version's mark.</summary>
public partial class ValidationPriorMarkTowerProjection: ComplianceWatchtowerProjectionBase
{
    public ValidationPriorMarkTowerProjection(uint version, bool subscribeFromPriorVersionMark)
    {
        Name = "ValidationPriorMarkTower";
        Version = version;
        if (subscribeFromPriorVersionMark) Options.SubscribeFromPriorVersionMark("towers-v2");
    }

    public void Apply(ValidationTallied _, ComplianceWatchtower tower) => tower.Reliefs++;
}

/// <summary>Marten's <c>PriorMarkTotalProjection</c>: a version-bumped multi-stream projection onto the prior mark.</summary>
public partial class ValidationPriorMarkDepartmentProjection: ComplianceMultiStreamProjectionBase
{
    public ValidationPriorMarkDepartmentProjection()
    {
        Name = "ValidationPriorMarkDepartment";
        Version = 3;
        Options.SubscribeFromPriorVersionMark("departments-v3");
        Identity<ValidationTallied>(x => x.DepartmentId);
    }

    public void Apply(ComplianceDepartment department, ValidationTallied _) => department.HeadCount++;
}

/// <summary>Marten's <c>PriorMarkEventProjection</c>: the documented use of the mark, on an event projection.</summary>
public partial class ValidationPriorMarkEventProjection: ComplianceEventProjection
{
    public ValidationPriorMarkEventProjection()
    {
        Name = "ValidationPriorMarkEvents";
        Version = 2;
        Options.SubscribeFromPriorVersionMark("notes-v2");
    }

    public ValidationNote Create(IEvent<ValidationTallied> e) => new() { Id = e.Data.TowerId };
}

/// <summary>Marten's <c>cannot_register_duplicate_projections_by_name.Projection1</c>.</summary>
public partial class ValidationSameNameProjection1: ComplianceEventProjection
{
    public ValidationSameNameProjection1() => Name = "Same";

    public ValidationNote Create(IEvent<ValidationTallied> e) => new() { Id = e.Data.TowerId };
}

/// <summary>Marten's <c>cannot_register_duplicate_projections_by_name.Projection2</c>.</summary>
public partial class ValidationSameNameProjection2: ComplianceEventProjection
{
    public ValidationSameNameProjection2() => Name = "Same";

    public ValidationNote Create(IEvent<ValidationTallied> e) => new() { Id = e.Data.TowerId };
}

#endregion

/// <summary>
/// Projection registrations a store refuses when it is built, and the neighbouring ones it accepts (jasperfx#1472).
/// </summary>
/// <remarks>
/// <para>
/// Ported from Marten's <c>cannot_register_duplicate_projections_by_name</c> and
/// <c>refusing_subscribe_from_prior_version_mark</c> (marten#6186), whose same-named classes exist in Polecat
/// (<c>Polecat.DaemonTests</c>) and Fisher. <see cref="NaturalKeyRegistrationCompliance{TFixture,TOperations,TQuerySession}" />
/// is the precedent for refusal at construction: each fact builds its own store, and the refusal is found anywhere in
/// the exception chain, since a store may wrap what its projection graph throws.
/// </para>
/// <para>
/// The prior-mark refusal: a new <c>Version</c> of an aggregate projection writes to a new, empty table, so started
/// from the prior version's mark it would build every document from the events after the mark only. The type of the
/// refusal is shared (<see cref="InvalidProjectionException" />); the message is product-owned, so a fact asserts only
/// that it names the aggregate. A store that runs projection backfills accepts the same registration with a backfill
/// declared, which <see cref="BackfillCompliance{TFixture,TOperations,TQuerySession}" /> covers; nothing here declares
/// one.
/// </para>
/// <para>
/// Left with the products: the composite-projection variants (they need <c>AddCompositeProjection</c>, gated
/// elsewhere), and Marten's <c>aggregation_projection_validation_rules</c> / <c>hand_written_projection_validation</c>,
/// which check CLR method signatures and belong in JasperFx's own unit tests.
/// </para>
/// </remarks>
public abstract class ProjectionValidationCompliance<TFixture, TOperations, TQuerySession>
    : EventStoreComplianceSuite<TFixture, TOperations, TQuerySession>
    where TFixture : EventStoreComplianceFixture<TOperations, TQuerySession>, new()
    where TOperations : TQuerySession, IStorageOperations
{
    private static void addEventTypes(ComplianceStoreConfig config)
    {
        config.SchemaName = "compliance_projection_validation";
        config.AddEventType<ValidationTallied>();
    }

    private static readonly Action<ComplianceStoreConfig> _configuration = addEventTypes;

    protected override Action<ComplianceStoreConfig> Configuration => _configuration;

    // Each fact builds its own store, and the ones that are refused must not have a store built first
    public override async ValueTask InitializeAsync()
    {
        await theFixture.InitializeAsync();
    }

    private static TException? find<TException>(Exception? e) where TException : Exception
    {
        while (e != null)
        {
            if (e is TException found) return found;
            if (e is AggregateException { InnerExceptions.Count: 1 } aggregate) e = aggregate.InnerExceptions[0];
            else e = e.InnerException;
        }

        return null;
    }

    private async Task<TException> refusedAsync<TException>(Action<ComplianceStoreConfig> register)
        where TException : Exception
    {
        Exception? thrown = null;
        try
        {
            await theFixture.ConfigureAsync(config =>
            {
                addEventTypes(config);
                register(config);
            });
        }
        catch (Exception e)
        {
            thrown = e;
        }

        thrown.ShouldNotBeNull("The store was built");
        var refusal = find<TException>(thrown);
        refusal.ShouldNotBeNull($"Expected {typeof(TException).Name} in the chain, but got {thrown}");
        return refusal;
    }

    private Task acceptedAsync(Action<ComplianceStoreConfig> register)
        => theFixture.ConfigureAsync(config =>
        {
            addEventTypes(config);
            register(config);
        });

    // Marten: cannot_register_duplicate_projections_by_name.cannot_register_duplicate_projection_names
    [Fact]
    public async Task two_projections_with_one_name_are_refused()
    {
        await refusedAsync<DuplicateSubscriptionNamesException>(config =>
        {
            config.AddProjection(new ValidationSameNameProjection1(), ProjectionLifecycle.Inline);
            config.AddProjection(new ValidationSameNameProjection2(), ProjectionLifecycle.Inline);
        });
    }

    // Marten: refusing_subscribe_from_prior_version_mark.a_version_bumped_single_stream_projection_is_refused
    [Fact]
    public async Task a_version_bumped_single_stream_projection_on_the_prior_mark_is_refused()
    {
        var refusal = await refusedAsync<InvalidProjectionException>(config =>
            config.AddProjection(new ValidationPriorMarkTowerProjection(2, true), ProjectionLifecycle.Async));

        refusal.Message.ShouldContain(nameof(ComplianceWatchtower));
    }

    // Marten: refusing_subscribe_from_prior_version_mark.a_version_bumped_multi_stream_projection_is_refused
    [Fact]
    public async Task a_version_bumped_multi_stream_projection_on_the_prior_mark_is_refused()
    {
        var refusal = await refusedAsync<InvalidProjectionException>(config =>
            config.AddProjection(new ValidationPriorMarkDepartmentProjection(), ProjectionLifecycle.Async));

        refusal.Message.ShouldContain(nameof(ComplianceDepartment));
    }

    // Marten: refusing_subscribe_from_prior_version_mark.a_version_bumped_aggregate_without_the_mark_is_accepted
    [Fact]
    public Task a_version_bumped_aggregate_without_the_mark_is_accepted()
        => acceptedAsync(config =>
            config.AddProjection(new ValidationPriorMarkTowerProjection(2, false), ProjectionLifecycle.Async));

    // Marten: refusing_subscribe_from_prior_version_mark.the_first_version_of_an_aggregate_with_the_mark_is_accepted
    // ("With no prior version, the mark is the projection's own progress: an ordinary resume")
    [Fact]
    public Task the_first_version_of_an_aggregate_with_the_mark_is_accepted()
        => acceptedAsync(config =>
            config.AddProjection(new ValidationPriorMarkTowerProjection(1, true), ProjectionLifecycle.Async));

    // Marten: refusing_subscribe_from_prior_version_mark.an_inline_aggregate_with_the_mark_is_accepted
    // ("The daemon never starts an inline projection, so the starting position is never read")
    [Fact]
    public Task an_inline_aggregate_with_the_mark_is_accepted()
        => acceptedAsync(config =>
            config.AddProjection(new ValidationPriorMarkTowerProjection(2, true), ProjectionLifecycle.Inline));

    // Marten: refusing_subscribe_from_prior_version_mark.a_version_bumped_event_projection_with_the_mark_is_accepted
    // ("The documented use: a new version that works on the documents the prior version wrote")
    [Fact]
    public Task a_version_bumped_event_projection_with_the_mark_is_accepted()
        => acceptedAsync(config =>
            config.AddProjection(new ValidationPriorMarkEventProjection(), ProjectionLifecycle.Async));
}
