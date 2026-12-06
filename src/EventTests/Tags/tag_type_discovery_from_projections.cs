using JasperFx.Core;
using JasperFx.Core.Reflection;
using JasperFx.Events;
using JasperFx.Events.Aggregation;
using JasperFx.Events.Projections;
using JasperFx.Events.Tags;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Shouldly;

namespace EventTests.Tags;

/// <summary>
/// jasperfx#1349: Marten's registration of projection identities as tag types, lifted onto <see cref="EventRegistry" />
/// so Polecat, Fisher and the in-memory store can call it too.
/// </summary>
public class tag_type_discovery_from_projections
{
    private readonly EventRegistry theRegistry = new() { AutoDiscoverTagTypes = true };

    private static IAggregateProjection projectionOf<TDoc>(Type identityType)
    {
        var projection = Substitute.For<IAggregateProjection>();
        projection.IdentityType.Returns(identityType);
        projection.AggregateType.Returns(typeof(TDoc));
        return projection;
    }

    [Fact]
    public void off_unless_a_store_turns_it_on()
    {
        new EventRegistry().AutoDiscoverTagTypes.ShouldBeFalse();
    }

    [Fact]
    public void a_strong_typed_identity_is_registered_for_its_aggregate()
    {
        var discovered = theRegistry.DiscoverTagTypesFrom([projectionOf<DiscoveredEnrollment>(typeof(EnrolleeId))]);

        var registration = theRegistry.FindTagType(typeof(EnrolleeId));
        registration.ShouldNotBeNull();
        registration.SimpleType.ShouldBe(typeof(Guid));
        registration.AggregateType.ShouldBe(typeof(DiscoveredEnrollment));
        registration.TableSuffix.ShouldBe("enrollee_id");

        discovered.ShouldBe([registration]);
    }

    [Fact]
    public void nothing_is_registered_when_it_is_off()
    {
        theRegistry.AutoDiscoverTagTypes = false;

        theRegistry.DiscoverTagTypesFrom([projectionOf<DiscoveredEnrollment>(typeof(EnrolleeId))]).ShouldBeEmpty();
        theRegistry.TagTypes.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(typeof(Guid))]
    [InlineData(typeof(string))]
    [InlineData(typeof(int))]
    [InlineData(typeof(long))]
    [InlineData(typeof(short))]
    public void a_primitive_identity_is_never_a_tag(Type identityType)
    {
        theRegistry.DiscoverTagTypesFrom([projectionOf<DiscoveredEnrollment>(identityType)]).ShouldBeEmpty();
        theRegistry.TagTypes.ShouldBeEmpty();
    }

    [Fact]
    public void an_explicit_registration_wins()
    {
        var explicitly = theRegistry.RegisterTagType<EnrolleeId>("custom_enrollee");

        theRegistry.DiscoverTagTypesFrom([projectionOf<DiscoveredEnrollment>(typeof(EnrolleeId))]).ShouldBeEmpty();

        theRegistry.FindTagType(typeof(EnrolleeId)).ShouldBeSameAs(explicitly);
        explicitly.TableSuffix.ShouldBe("custom_enrollee");
    }

    [Fact]
    public void the_first_projection_keyed_by_a_tag_type_owns_it()
    {
        theRegistry.DiscoverTagTypesFrom([
            projectionOf<DiscoveredEnrollment>(typeof(EnrolleeId)),
            projectionOf<DiscoveredRoster>(typeof(EnrolleeId))
        ]).Count.ShouldBe(1);

        theRegistry.FindTagType(typeof(EnrolleeId))!.AggregateType.ShouldBe(typeof(DiscoveredEnrollment));
    }

    [Fact]
    public void anything_that_is_not_an_aggregate_projection_is_skipped()
    {
        theRegistry.DiscoverTagTypesFrom([new object(), "not a projection"]).ShouldBeEmpty();
    }

    [Fact]
    public void a_projection_wrapper_is_looked_through()
    {
        var inner = projectionOf<DiscoveredEnrollment>(typeof(EnrolleeId));
        var wrapper = Substitute.For<IProjectionWrapper>();
        wrapper.InnerProjection.Returns(inner);

        theRegistry.DiscoverTagTypesFrom([wrapper]).Count.ShouldBe(1);
        theRegistry.FindTagType(typeof(EnrolleeId)).ShouldNotBeNull();
    }

    [Fact]
    public void a_store_keeps_its_own_default_suffix()
    {
        var registry = new PerCharacterSuffixRegistry { AutoDiscoverTagTypes = true };

        registry.DiscoverTagTypesFrom([projectionOf<DiscoveredEnrollment>(typeof(SSNumber))]);

        registry.FindTagType(typeof(SSNumber))!.TableSuffix.ShouldBe("s_s_number");
    }

    [Fact]
    public void an_identity_that_is_not_a_strong_typed_identifier_is_passed_over_quietly()
    {
        var logger = new RecordingLogger();

        theRegistry.DiscoverTagTypesFrom([projectionOf<DiscoveredEnrollment>(typeof(NotAWrapper))], logger)
            .ShouldBeEmpty();

        theRegistry.TagTypes.ShouldBeEmpty();
        logger.Warnings.ShouldBeEmpty();
    }

    [Fact]
    public void the_same_failure_with_no_jit_is_not_ordinary()
    {
        // marten#5649: under Native AOT a trimmed tag reports itself the same way as a type that is not a wrapper
        var notAWrapper = new InvalidValueTypeException(typeof(NotAWrapper), "not a wrapper");

        EventRegistry.IsToleratedTagDiscoveryFailure(notAWrapper, canEmit: true).ShouldBeTrue();
        EventRegistry.IsToleratedTagDiscoveryFailure(new System.Reflection.TargetInvocationException(notAWrapper),
            canEmit: true).ShouldBeTrue();
        EventRegistry.IsToleratedTagDiscoveryFailure(notAWrapper, canEmit: false).ShouldBeFalse();
        EventRegistry.IsToleratedTagDiscoveryFailure(new NotSupportedException(), canEmit: true).ShouldBeFalse();
    }

    private class PerCharacterSuffixRegistry : EventRegistry
    {
        protected override string DefaultTagTableSuffixFor(Type tagType)
            => string.Concat(tagType.Name.Select((c, i) => i > 0 && char.IsUpper(c) ? "_" + char.ToLowerInvariant(c) : char.ToLowerInvariant(c).ToString()));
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

public class DiscoveredEnrollment;

public class DiscoveredRoster;

/// <summary>Two properties, so it is not a single-value wrapper.</summary>
public record NotAWrapper(Guid First, Guid Second);
