using System.Reflection;
using JasperFx.Core;
using JasperFx.Core.Reflection;
using JasperFx.Events.Aggregation;
using JasperFx.Events.Daemon;
using Shouldly;

namespace EventTests.Projections;

/// <summary>
///     jasperfx#1403: <see cref="AggregateVersioning.VersionMemberFor" /> is the one rule for finding a version
///     member, used by <see cref="AggregateVersioning{T}" /> and called by Marten, Polecat, Fisher and Wolverine
///     for documents and commands. The shapes are the ones Wolverine's parity tests
///     (<c>finding_the_command_version_member_6478</c>) pinned while Wolverine kept its own copy of the rule, plus
///     <see cref="AggregateVersioningTests" />' aggregates, so the rule's edge cases are pinned here, where it lives.
/// </summary>
public class AggregateVersioningVersionMemberForTests
{
    public static IEnumerable<object?[]> Shapes() =>
    [
        // Ported from Wolverine's finding_the_command_version_member_6478
        [typeof(NoVersionMember1403), null],
        [typeof(IntVersionProperty1403), nameof(IntVersionProperty1403.Version)],
        [typeof(LongVersionProperty1403), nameof(LongVersionProperty1403.Version)],
        [typeof(LowerCaseVersionField1403), nameof(LowerCaseVersionField1403.version)],
        [typeof(UpperCaseVersionProperty1403), nameof(UpperCaseVersionProperty1403.VERSION)],
        [typeof(PrivateSetterVersion1403), nameof(PrivateSetterVersion1403.Version)],
        [typeof(ReadOnlyVersionProperty1403), null],
        [typeof(StringVersionProperty1403), null],
        [typeof(IgnoredVersionProperty1403), null],
        [typeof(MarkedMemberWinsOverVersionName1403), nameof(MarkedMemberWinsOverVersionName1403.ExpectedRevision)],
        [typeof(MarkedFieldWinsOverVersionProperty1403), nameof(MarkedFieldWinsOverVersionProperty1403.Revision)],
        [typeof(MarkedStringMemberIsNotAVersion1403), nameof(MarkedStringMemberIsNotAVersion1403.Version)],
        [typeof(InheritedVersionProperty1403), nameof(VersionedCommandBase1403.Version)],
        [typeof(StructCommandWithVersion1403), nameof(StructCommandWithVersion1403.Version)],

        // A few more corners of the same rule
        [typeof(ShortVersionProperty1403), null],
        [typeof(NonPublicVersionProperty1403), "Version"],
        [typeof(PropertyBeatsFieldOfTheSameName1403), "Version"],
        [typeof(IgnoredPropertyFallsThroughToField1403), "VERSION"],
        [typeof(StaticVersionIsNotAnInstanceMember1403), null],
        [typeof(ReadonlyVersionField1403), nameof(ReadonlyVersionField1403.Version)],

        // AggregateVersioningTests' aggregates
        [typeof(ConventionalVersionedAggregate), "Version"],
        [typeof(ConventionalVersionedAggregate2), "Version"],
        [typeof(ConventionalVersionedAggregate3), "Version"],
        [typeof(ConventionalVersionedAggregate4), "Version"],
        [typeof(ConventionalVersionedAggregate5), null],
        [typeof(ConventionalVersionedAggregate6), "VersionOverride"],
        [typeof(ConventionalVersionedAggregate6Field), "VersionOverride"],
        [typeof(ConventionalVersionedAggregate7), null]
    ];

    [Theory]
    [MemberData(nameof(Shapes))]
    public void finds_the_version_member(Type type, string? expected)
    {
        var member = AggregateVersioning.VersionMemberFor(type);

        (member?.Name).ShouldBe(expected);
    }

    [Theory]
    [MemberData(nameof(Shapes))]
    public void the_generic_versioning_applies_the_same_rule(Type type, string? expected)
    {
        var versioning = (IAggregateVersioning)Activator.CreateInstance(
            typeof(AggregateVersioning<>).MakeGenericType(type), AggregationScope.SingleStream)!;

        (versioning.VersionMember?.Name).ShouldBe(expected);
        describe(versioning.VersionMember).ShouldBe(describe(AggregateVersioning.VersionMemberFor(type)));
    }

    [Fact]
    public void the_member_found_on_a_base_type_is_the_base_types_own()
    {
        var member = AggregateVersioning.VersionMemberFor(typeof(InheritedVersionProperty1403)).ShouldNotBeNull();

        member.DeclaringType.ShouldBe(typeof(VersionedCommandBase1403));
    }

    [Fact]
    public void a_null_type_is_refused()
    {
        Should.Throw<ArgumentNullException>(() => AggregateVersioning.VersionMemberFor(null!));
    }

    private static string? describe(MemberInfo? member) =>
        member == null ? null : $"{member.DeclaringType!.FullNameInCode()}.{member.Name} ({member.MemberType})";
}

public record NoVersionMember1403(Guid Id, string Name);

public record IntVersionProperty1403(Guid Id, int Version);

public record LongVersionProperty1403(Guid Id, long Version);

public class LowerCaseVersionField1403
{
    public Guid Id;
    public long version;
}

public class UpperCaseVersionProperty1403
{
    public Guid Id { get; set; }
    public int VERSION { get; set; }
}

public class PrivateSetterVersion1403
{
    public Guid Id { get; set; }
    public long Version { get; private set; }
}

public class ReadOnlyVersionProperty1403
{
    public Guid Id { get; set; }
    public long Version => 3;
}

public record StringVersionProperty1403(Guid Id, string Version);

public class IgnoredVersionProperty1403
{
    public Guid Id { get; set; }

    [JasperFxIgnore]
    public long Version { get; set; }
}

public class MarkedMemberWinsOverVersionName1403
{
    public Guid Id { get; set; }
    public long Version { get; set; }

    [Version]
    public long ExpectedRevision { get; set; }
}

public class MarkedFieldWinsOverVersionProperty1403
{
    public Guid Id { get; set; }
    public long Version { get; set; }

    [Version]
    public int Revision;
}

public class MarkedStringMemberIsNotAVersion1403
{
    public Guid Id { get; set; }

    [Version]
    public string Tag { get; set; } = "";

    public int Version { get; set; }
}

public abstract class VersionedCommandBase1403
{
    public long Version { get; set; }
}

public class InheritedVersionProperty1403 : VersionedCommandBase1403
{
    public Guid Id { get; set; }
}

public record struct StructCommandWithVersion1403(Guid Id, long Version);

// Only int and long count
public class ShortVersionProperty1403
{
    public short Version { get; set; }
}

// Non-public members count
public class NonPublicVersionProperty1403
{
    private long Version { get; set; }
}

// Writable properties come before fields
public class PropertyBeatsFieldOfTheSameName1403
{
    public long version;
    public long Version { get; set; }
}

// [JasperFxIgnore] only takes the member it marks out of the running
public class IgnoredPropertyFallsThroughToField1403
{
    [JasperFxIgnore]
    public long Version { get; set; }

    public long VERSION;
}

// Instance members only
public class StaticVersionIsNotAnInstanceMember1403
{
    public static long Version { get; set; }
}

// A readonly field is not filtered out (only properties have to be writable)
public class ReadonlyVersionField1403
{
    public readonly long Version;
}
