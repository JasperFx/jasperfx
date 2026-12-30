using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using JasperFx.Core.Reflection;
using JasperFx.Events.Projections;
using JasperFx.Events.Projections.Definitions;

namespace JasperFx.Events.Aggregation;

public abstract partial class JasperFxMultiStreamProjectionBase<TDoc, TId, TOperations, TQuerySession>
{
    private (bool Known, long Hash, string Reason)? _groupingCode;
    private bool _groupingMayReadVersion = true;

    internal override bool RerunsCustomGrouping
        => (_customSlicer != null || _defaultSlicer.HasLookupGrouping) &&
           Options.SliceIndex is { CustomGroupingReplay: not SliceIndexGroupingReplay.AsRecorded };

    // jasperfx#1571: the rows of a slice index are what the grouping answered when an event was applied. They only stand
    // for what it would answer now while everything that decides it is the same: the rules, the event types, and the code
    // of the projection class apart from its handlers (constructors, the lambdas in them, helper methods), as the source
    // generator hashed it. A helper in another class isn't seen.
    internal override bool TryGetGroupingCode(out long hash, out string reason)
    {
        _groupingCode ??= computeGroupingCode();
        (var known, hash, reason) = _groupingCode.Value;
        return known;
    }

    internal override bool GroupingMayReadVersion => !TryGetGroupingCode(out _, out _) || _groupingMayReadVersion;

    private (bool, long, string) computeGroupingCode()
    {
        var definition = DescribeGrouping();
        _groupingMayReadVersion = definition.ReadsVersion != false;
        return definition.Code == ProjectionCodeVisibility.Visible
            ? (true, GroupingCode.HashOf(definition), string.Empty)
            : (false, 0, string.Join("; ", definition.CodeNotes));
    }

    internal ProjectionDefinition DescribeGrouping()
    {
        var builder = new ProjectionDefinitionBuilder(Name, Version);
        builder.Set(DefinitionKeys.Identity, GroupingCode.IdentityOf(typeof(TId)));
        describeIdentityRules(builder);
        builder.CodeOfProjection(GetType());

        // A grouper with a class of its own, or a rule that was added from outside the projection class
        var types = _customSlicer != null ? [_customSlicer.GetType()] : _defaultSlicer.Rules.Code;
        foreach (var type in types)
        {
            builder.CodeOfGrouping(type, GetType());
        }

        foreach (var eventType in AllEventTypes) builder.Handler(eventType, "handled");
        if (StreamType != null) builder.Set(DefinitionKeys.StreamTypeFilter, DefinitionTypeNames.For(StreamType));
        if (IncludeArchivedEvents) builder.Set(DefinitionKeys.IncludeArchived, "true");

        return builder.Build();
    }
}

internal static class GroupingCode
{
    /// <summary>An identity's type, and the type of the value in a strong-typed id, which is what an index holds.</summary>
    public static string IdentityOf(Type type)
    {
        var name = DefinitionTypeNames.For(type);
        return StrongTypedIdResolver.TryResolve(type, out var info, StrongTypedIdStyle.AnyType)
            ? $"{name} of {DefinitionTypeNames.For(info.SimpleType)}"
            : name;
    }

    /// <summary>
    /// A positive hash of what decides who gets an event. Not the handlers: what they do with an event has nothing to do
    /// with that.
    /// </summary>
    public static long HashOf(ProjectionDefinition definition)
    {
        var hash = BinaryPrimitives.ReadInt64BigEndian(SHA256.HashData(Encoding.UTF8.GetBytes(TextOf(definition)))) &
                   long.MaxValue;

        // 0 marks an index whose rows are not known to come from one grouping
        return Math.Max(hash, 1);
    }

    public static string TextOf(ProjectionDefinition definition)
    {
        var text = new StringBuilder();
        text.Append(definition.Scheme);
        foreach (var (key, value) in definition.Components)
        {
            if (DefinitionKeys.IsCode(key) && DefinitionKeys.CodeComponent(key) != "class") continue;

            text.Append('\n').Append(key).Append('=').Append(value);
        }

        return text.ToString();
    }
}
