using JasperFx.Events;
using JasperFx.Events.Aggregation;
using JasperFx.Events.Projections;
using JasperFx.Events.Tags;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Shouldly;

namespace EventTests.Tags;

public record struct ValidationMoment(DateTime Value);

public record struct ValidationDay(DateOnly Value);

public record struct ValidationWeek(string Value);

public record struct ValidationTicket(Guid Value);

public record struct ValidationCount(int Value);

public record struct ValidationAccount(long Value);

public record struct ValidationShelf(short Value);

public class ValidationTally;

/// <summary>
/// jasperfx#1526: the tag value-type check lifted from the three copies of <c>EventGraph.TagTypes.cs</c> in Marten,
/// Polecat and Fisher (marten#6331, polecat#1237, fisher#776).
/// </summary>
public class tag_value_type_validation
{
    private readonly EventRegistry theRegistry = new();

    private static IAggregateProjection projectionOf(Type identityType)
    {
        var projection = Substitute.For<IAggregateProjection>();
        projection.IdentityType.Returns(identityType);
        projection.AggregateType.Returns(typeof(ValidationTally));
        return projection;
    }

    [Fact]
    public void the_default_value_types_are_the_shared_list()
    {
        theRegistry.StorableTagValueTypes.ShouldBe(TagValueCodec.SupportedValueTypes);

        foreach (var type in TagValueCodec.SupportedValueTypes)
        {
            theRegistry.CanStoreTagValueType(type).ShouldBeTrue();
        }

        theRegistry.CanStoreTagValueType(typeof(DateTime)).ShouldBeFalse();
        theRegistry.CanStoreTagValueType(typeof(decimal)).ShouldBeFalse();
    }

    [Fact]
    public void the_message_names_the_value_the_tag_and_what_is_supported()
    {
        var message = theRegistry.UnsupportedTagValueTypeMessage(typeof(ValidationMoment), typeof(DateTime));

        message.ShouldContain("Unsupported tag value type 'DateTime'");
        message.ShouldContain(nameof(ValidationMoment));
        message.ShouldContain("Supported types: String, Guid, Int32, Int64, Int16, DateOnly");
    }

    [Fact]
    public void register_tag_type_refuses_a_date_time_tag_and_registers_nothing()
    {
        Should.Throw<InvalidOperationException>(() => theRegistry.RegisterTagType<ValidationMoment>())
            .Message.ShouldContain("Unsupported tag value type 'DateTime'");

        theRegistry.FindTagType(typeof(ValidationMoment)).ShouldBeNull();
        theRegistry.TagTypes.ShouldBeEmpty();
    }

    [Fact]
    public void register_tag_type_with_a_table_suffix_refuses_a_date_time_tag()
    {
        Should.Throw<InvalidOperationException>(() => theRegistry.RegisterTagType<ValidationMoment>("moment"))
            .Message.ShouldContain("Unsupported tag value type 'DateTime'");

        theRegistry.FindTagType(typeof(ValidationMoment)).ShouldBeNull();
    }

    [Fact]
    public void the_explicit_unwrapper_overload_refuses_an_unsupported_inner_type()
    {
        Should.Throw<InvalidOperationException>(() =>
                theRegistry.RegisterTagType<ValidationMoment, DateTime>(x => x.Value, "moment"))
            .Message.ShouldContain("Unsupported tag value type 'DateTime'");

        theRegistry.FindTagType(typeof(ValidationMoment)).ShouldBeNull();
    }

    [Fact]
    public void supported_inner_types_still_register()
    {
        theRegistry.RegisterTagType<ValidationWeek>().SimpleType.ShouldBe(typeof(string));
        theRegistry.RegisterTagType<ValidationTicket>("ticket").SimpleType.ShouldBe(typeof(Guid));
        theRegistry.RegisterTagType<ValidationCount>().SimpleType.ShouldBe(typeof(int));
        theRegistry.RegisterTagType<ValidationAccount>().SimpleType.ShouldBe(typeof(long));
        theRegistry.RegisterTagType<ValidationShelf>().SimpleType.ShouldBe(typeof(short));
        theRegistry.RegisterTagType<ValidationDay>().SimpleType.ShouldBe(typeof(DateOnly));
    }

    [Fact]
    public void the_explicit_unwrapper_overload_accepts_a_date_only_tag()
    {
        theRegistry.RegisterTagType<ValidationDay, DateOnly>(x => x.Value, "day").SimpleType.ShouldBe(typeof(DateOnly));
    }

    [Fact]
    public void a_store_can_narrow_the_value_types()
    {
        var registry = new GuidOnlyRegistry();

        Should.Throw<InvalidOperationException>(() => registry.RegisterTagType<ValidationWeek>())
            .Message.ShouldContain("Supported types: Guid.");
        Should.Throw<InvalidOperationException>(() => registry.RegisterTagType<ValidationWeek, string>(x => x.Value))
            .Message.ShouldContain("Unsupported tag value type 'String'");

        registry.RegisterTagType<ValidationTicket>().SimpleType.ShouldBe(typeof(Guid));
    }

    [Fact]
    public void a_store_can_widen_the_value_types()
    {
        var registry = new DateTimeToleratingRegistry();

        registry.RegisterTagType<ValidationMoment>().SimpleType.ShouldBe(typeof(DateTime));
    }

    [Fact]
    public void assert_tag_types_are_supported_passes_over_supported_registrations()
    {
        theRegistry.RegisterTagType<ValidationTicket>();

        Should.NotThrow(() => theRegistry.AssertTagTypesAreSupported());
    }

    [Fact]
    public void assert_tag_types_are_supported_refuses_a_registration_made_around_the_check()
    {
        // What a store's own discovery could add through AddTagType, which checks nothing
        var registry = new AddingRegistry();
        registry.Add(TagTypeRegistration.FromUnwrapper<ValidationMoment, DateTime>(x => x.Value, "moment"));
        registry.Add(TagTypeRegistration.FromUnwrapper<ValidationTicket, Guid>(x => x.Value, "ticket"));

        var ex = Should.Throw<InvalidOperationException>(() => registry.AssertTagTypesAreSupported());
        ex.Message.ShouldContain("Unsupported tag value type 'DateTime'");
        ex.Message.ShouldNotContain(nameof(ValidationTicket));
    }

    [Fact]
    public void register_tag_type_refuses_an_unsupported_registration_already_there()
    {
        var registry = new AddingRegistry();
        registry.Add(TagTypeRegistration.FromUnwrapper<ValidationMoment, DateTime>(x => x.Value, "moment"));

        Should.Throw<InvalidOperationException>(() => registry.RegisterTagType<ValidationMoment>())
            .Message.ShouldContain("Unsupported tag value type 'DateTime'");
    }

    [Fact]
    public void projections_for_tag_discovery_leave_out_an_identity_wrapping_an_unsupported_type_and_say_why()
    {
        var logger = new RecordingLogger();
        var projection = projectionOf(typeof(ValidationMoment));

        theRegistry.ProjectionsForTagDiscovery([projection], logger).ShouldBeEmpty();

        logger.Warnings.ShouldHaveSingleItem().ShouldContain("Unsupported tag value type 'DateTime'");
    }

    [Fact]
    public void projections_for_tag_discovery_keep_what_they_can_store()
    {
        var logger = new RecordingLogger();
        var ticket = projectionOf(typeof(ValidationTicket));
        var rawGuid = projectionOf(typeof(Guid));
        var notAProjection = new object();

        theRegistry.ProjectionsForTagDiscovery([ticket, rawGuid, notAProjection], logger)
            .ShouldBe([ticket, rawGuid, notAProjection]);

        logger.Warnings.ShouldBeEmpty();
    }

    [Fact]
    public void projections_for_tag_discovery_look_through_a_wrapper()
    {
        var inner = projectionOf(typeof(ValidationMoment));
        var wrapper = Substitute.For<IProjectionWrapper>();
        wrapper.InnerProjection.Returns(inner);

        theRegistry.ProjectionsForTagDiscovery([wrapper], null).ShouldBeEmpty();
    }

    [Fact]
    public void discovery_passes_over_an_identity_wrapping_an_unsupported_type_and_says_why()
    {
        // Before jasperfx#1526 discovery registered it, and the store refused it when it was built
        theRegistry.AutoDiscoverTagTypes = true;
        var logger = new RecordingLogger();

        theRegistry.DiscoverTagTypesFrom([projectionOf(typeof(ValidationMoment))], logger).ShouldBeEmpty();

        theRegistry.FindTagType(typeof(ValidationMoment)).ShouldBeNull();
        logger.Warnings.ShouldHaveSingleItem().ShouldContain("Unsupported tag value type 'DateTime'");
        Should.NotThrow(() => theRegistry.AssertTagTypesAreSupported());
    }

    [Fact]
    public void discovery_keeps_an_identity_it_can_store()
    {
        theRegistry.AutoDiscoverTagTypes = true;
        var logger = new RecordingLogger();

        theRegistry.DiscoverTagTypesFrom([projectionOf(typeof(ValidationTicket))], logger).Count.ShouldBe(1);

        theRegistry.FindTagType(typeof(ValidationTicket))!.SimpleType.ShouldBe(typeof(Guid));
        logger.Warnings.ShouldBeEmpty();
    }

    [Fact]
    public void discovery_follows_a_store_that_narrows_the_value_types()
    {
        var registry = new GuidOnlyRegistry { AutoDiscoverTagTypes = true };
        var logger = new RecordingLogger();

        registry.DiscoverTagTypesFrom([projectionOf(typeof(ValidationWeek))], logger).ShouldBeEmpty();

        logger.Warnings.ShouldHaveSingleItem().ShouldContain("Unsupported tag value type 'String'");
    }

    private class GuidOnlyRegistry : EventRegistry
    {
        public override IReadOnlyList<Type> StorableTagValueTypes { get; } = [typeof(Guid)];
    }

    private class DateTimeToleratingRegistry : EventRegistry
    {
        public override bool CanStoreTagValueType(Type valueType)
            => valueType == typeof(DateTime) || base.CanStoreTagValueType(valueType);
    }

    private class AddingRegistry : EventRegistry
    {
        public void Add(ITagTypeRegistration registration) => AddTagType(registration);
    }

    private class RecordingLogger : ILogger
    {
        public List<string> Warnings { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning) Warnings.Add(formatter(state, exception));
        }
    }
}
