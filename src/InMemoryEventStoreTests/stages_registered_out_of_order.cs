using JasperFx.Events.Daemon;
using JasperFx.Events.InMemory;
using JasperFx.Events.Projections;
using JasperFx.Events.Projections.Definitions;
using Microsoft.Extensions.Logging;
using Shouldly;

namespace InMemoryEventStoreTests;

/// <summary>
/// jasperfx#1573: a composite runs its stages in the order they were registered in. An application may count on that, so it
/// stays until the next major version, with a warning, and such a composite isn't rebuilt by identity. jasperfx#1580:
/// unless it runs them in the order of their numbers with RunStagesInNumberOrder.
/// </summary>
public class stages_registered_out_of_order : IAsyncLifetime
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    private readonly InMemoryDocumentStore theStore = new();
    private readonly WarningLog theLog = new();
    private readonly Guid theOrder = Guid.NewGuid();
    private InMemoryEventDatabase theDatabase = null!;
    private IProjectionDaemon theDaemon = null!;

    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    // The customers of stage 2 take the orders of stage 3
    private readonly InMemoryComposite ordersFirst =
        new InMemoryComposite("Shop").With(new CbOrderProjection(), 3).With(new CbCustomerProjection(), 2);

    private readonly InMemoryComposite customersFirst =
        new InMemoryComposite("Shop").With(new CbCustomerProjection(), 2).With(new CbOrderProjection(), 3);

    public async ValueTask InitializeAsync()
    {
        foreach (var type in new[]
                     { typeof(CbOrderPlaced), typeof(CbOrderChanged), typeof(CbOrderCancelled), typeof(CbCustomerRenamed) })
        {
            theStore.Events.AddEventType(type);
        }

        theDatabase = (InMemoryEventDatabase)(await theStore.AllDatabases()).Single();
    }

    public async ValueTask DisposeAsync()
    {
        if (theDaemon == null!) return;
        await theDaemon.StopAllAsync();
        theDaemon.Dispose();
    }

    private async Task<CbCustomer> theCustomerAsync()
    {
        await using var query = theStore.QuerySession();
        return (await query.LoadAsync<CbCustomer>("customer1", Cancellation)).ShouldNotBeNull();
    }

    private async Task runAsync(InMemoryComposite composite)
    {
        composite.Options.RebuildStrategy = RebuildStrategy.ByIdentity;
        theStore.Projections.Add(composite, ProjectionLifecycle.Async);

        await using (var session = theStore.LightweightSession())
        {
            session.Events.Append(theOrder, new CbOrderPlaced("customer1", 10));
            session.Events.Append(Guid.NewGuid(), new CbCustomerRenamed("customer1", "One"));
            await session.SaveChangesAsync(Cancellation);
        }

        theDaemon = await theStore.BuildProjectionDaemonAsync(logger: theLog);
        await theDaemon.StartAllAsync();
        await theDatabase.WaitForNonStaleProjectionDataAsync(Timeout);
    }

    [Fact]
    public async Task the_stage_registered_first_runs_first()
    {
        await runAsync(ordersFirst);

        var customer = await theCustomerAsync();
        customer.Name.ShouldBe("One");
        customer.Orders[theOrder].ShouldBe(10);
    }

    [Fact]
    public async Task registered_in_order_the_lower_stage_gets_nothing_of_the_higher_one()
    {
        await runAsync(customersFirst);

        var customer = await theCustomerAsync();
        customer.Name.ShouldBe("One");
        customer.Orders.ShouldBeEmpty();
        customersFirst.StagesRunOutOfOrder().ShouldBeNull();
        theLog.Warnings.ShouldNotContain(x => x.Contains("order of their numbers"));
    }

    [Fact]
    public async Task there_is_one_warning_that_names_the_composite_and_both_orders()
    {
        await runAsync(ordersFirst);
        await theDaemon.StopAllAsync();
        await theDaemon.StartAllAsync();

        var warning = theLog.Warnings.Where(x => x.Contains("order of their numbers")).ShouldHaveSingleItem();
        warning.ShouldContain("'Shop'");
        warning.ShouldContain("3, 2");
        warning.ShouldContain("2, 3");
    }

    [Fact]
    public async Task it_is_rebuilt_by_sequence_and_keeps_its_result()
    {
        await runAsync(ordersFirst);

        var decision = RebuildStrategyDecision.For(ordersFirst.Options, ordersFirst, theStore);
        decision.FellBack.ShouldBeTrue();
        decision.Reason.ShouldContain("in the order they were registered in (3, 2)");

        await theDaemon.RebuildProjectionAsync("Shop", Timeout, Cancellation);

        (await theCustomerAsync()).Orders[theOrder].ShouldBe(10);
    }

    // jasperfx#1580: the stages run in the order of their numbers, the default of the next major version
    [Fact]
    public async Task with_run_stages_in_number_order_the_lower_stage_runs_first()
    {
        ordersFirst.RunStagesInNumberOrder = true;
        await runAsync(ordersFirst);

        var customer = await theCustomerAsync();
        customer.Name.ShouldBe("One");
        customer.Orders.ShouldBeEmpty();
        ordersFirst.StagesRunOutOfOrder().ShouldBeNull();
        theLog.Warnings.ShouldNotContain(x => x.Contains("order of their numbers"));
    }

    [Fact]
    public async Task with_run_stages_in_number_order_the_order_is_no_reason_to_rebuild_by_sequence()
    {
        ordersFirst.RunStagesInNumberOrder = true;
        await runAsync(ordersFirst);

        var decision = RebuildStrategyDecision.For(ordersFirst.Options, ordersFirst, theStore);
        decision.FellBack.ShouldBeFalse(decision.Reason);
        decision.Effective.ShouldBe(RebuildStrategy.ByIdentity);

        await theDaemon.RebuildProjectionAsync("Shop", Timeout, Cancellation);
        (await theCustomerAsync()).Orders.ShouldBeEmpty();
    }

    [Fact]
    public void the_setting_can_be_turned_off_again_before_the_composite_runs()
    {
        ordersFirst.RunStagesInNumberOrder = true;
        ordersFirst.RunStagesInNumberOrder = false;

        ordersFirst.StagesRunOutOfOrder().ShouldBe([3, 2]);
    }

    [Fact]
    public void a_stage_registered_after_the_setting_goes_in_its_place()
    {
        var composite = new InMemoryComposite("Shop") { RunStagesInNumberOrder = true };
        composite.With(new CbOrderProjection(), 3).With(new CbCustomerProjection(), 2);

        composite.StagesRunOutOfOrder().ShouldBeNull();
    }

    // The definition notices a change of the order, and only that
    [Fact]
    public void the_definition_says_when_the_setting_changes_the_order()
    {
        var before = ProjectionDefinition.For(ordersFirst);
        before.Components.ShouldNotContainKey(DefinitionKeys.CompositeStageOrder);

        ordersFirst.RunStagesInNumberOrder = true;
        var after = ProjectionDefinition.For(ordersFirst);
        after.Components[DefinitionKeys.CompositeStageOrder].ShouldBe("numbers");
        after.ShouldNotBe(before);
    }

    [Fact]
    public void the_definition_of_a_composite_registered_in_order_stays_the_same()
    {
        var before = ProjectionDefinition.For(customersFirst);

        customersFirst.RunStagesInNumberOrder = true;

        ProjectionDefinition.For(customersFirst).ShouldBe(before);
    }

    private class WarningLog : ILogger
    {
        private readonly List<string> _warnings = new();

        public IReadOnlyList<string> Warnings
        {
            get
            {
                lock (_warnings) return _warnings.ToArray();
            }
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel != LogLevel.Warning) return;
            lock (_warnings) _warnings.Add(formatter(state, exception));
        }
    }
}
