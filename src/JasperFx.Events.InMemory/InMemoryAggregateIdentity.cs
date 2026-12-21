using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using JasperFx.Core.Reflection;
using JasperFx.Events.Aggregation;
using JasperFx.Events.InMemory.Projections;
using JasperFx.Events.Projections;

namespace JasperFx.Events.InMemory;

/// <summary>
/// How an aggregate's identity relates to its stream on the in-memory prototyping store (jasperfx#964).
/// </summary>
[UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Prototyping store; not AOT-compatible.")]
[UnconditionalSuppressMessage("Trimming", "IL2070", Justification = "Prototyping store; not AOT-compatible.")]
[UnconditionalSuppressMessage("Trimming", "IL2072", Justification = "Prototyping store; not AOT-compatible.")]
[UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Prototyping store; not AOT-compatible.")]
internal static class InMemoryAggregateIdentity
{
    private static readonly ConcurrentDictionary<Type, MemberInfo?> IdMembers = new();

    internal static MemberInfo? FindIdMember(Type aggregateType)
        => IdMembers.GetOrAdd(aggregateType,
            static type => DocumentIdentity.FindIdMember(type, isIdentityType));

    private static bool isIdentityType(Type type)
    {
        type = Nullable.GetUnderlyingType(type) ?? type;
        if (DocumentIdentity.ValidIdTypes.Contains(type)) return true;
        return tryValueType(type, out _);
    }

    /// <summary>
    /// The aggregate's own identity type -- the type its single-stream projection has to be closed over
    /// for the source-generated evolver to match. An aggregate with no identity member at all (a bare
    /// stub, <c>public record Appointment;</c>) takes the stream's identity type, so design-first stubs
    /// can be folded before they grow an <c>Id</c>.
    /// </summary>
    internal static Type ResolveIdType(Type aggregateType, StreamIdentity streamIdentity)
    {
        var member = FindIdMember(aggregateType);
        if (member is null)
        {
            // jasperfx#1343: an identity-less [BoundaryAggregate] is folded by the IGeneratedSyncEvolver<TDoc, string>
            // the source generator emits for it, as on Fisher, so string is the only identity that finds it. So is a
            // type the generator inferred as a boundary aggregate from a use as a DCB boundary model (jasperfx#1454).
            if (BoundaryAggregates.IsBoundaryAggregate(aggregateType)) return typeof(string);

            // jasperfx#1420: an identity-less [AggregateByTag] document is keyed by its tag, and the source generator
            // keys its evolver the same way
            if (aggregateType.GetCustomAttribute<AggregateByTagAttribute>(false) is { } byTag) return byTag.TagType;

            return streamIdentity == StreamIdentity.AsGuid ? typeof(Guid) : typeof(string);
        }

        var idType = member is PropertyInfo property ? property.PropertyType : ((FieldInfo)member).FieldType;
        return Nullable.GetUnderlyingType(idType) ?? idType;
    }

    internal static ProjectionBase CreateLiveProjection<TDoc>(Type idType)
    {
#pragma warning disable CS8714 // TDoc is unconstrained by the factory contract; the projection requires notnull
        ProjectionBase projection =
            idType == typeof(Guid) ? new SingleStreamProjection<TDoc, Guid>()
            : idType == typeof(string) ? new SingleStreamProjection<TDoc, string>()
            : idType == typeof(int) ? new SingleStreamProjection<TDoc, int>()
            : idType == typeof(long) ? new SingleStreamProjection<TDoc, long>()
            : typeof(SingleStreamProjection<,>).CloseAndBuildAs<ProjectionBase>(typeof(TDoc), idType);
#pragma warning restore CS8714

        projection.Lifecycle = ProjectionLifecycle.Live;
        return projection;
    }

    /// <summary>
    /// jasperfx#1420: the single-tag projection <c>Snapshot&lt;T&gt;()</c> registers for an
    /// <see cref="AggregateByTagAttribute" /> document, keyed by the document's identity member (the tag, or the simple
    /// value it wraps) or, with no identity member, by the tag itself.
    /// </summary>
    internal static ProjectionBase CreateSingleTagProjection(Type documentType, Type tagType)
    {
        var member = FindIdMember(documentType);
        var idType = member switch
        {
            PropertyInfo property => property.PropertyType,
            FieldInfo field => field.FieldType,
            _ => tagType
        };

        idType = Nullable.GetUnderlyingType(idType) ?? idType;

        try
        {
            return typeof(SingleTagProjection<,,>).CloseAndBuildAs<ProjectionBase>(documentType, tagType, idType);
        }
        catch (TargetInvocationException e) when (e.InnerException != null)
        {
            // An identity that is neither the tag nor the simple value it wraps, refused by the projection itself
            throw new InvalidProjectionException(
                $"{documentType.FullNameInCode()} is marked [AggregateByTag(typeof({tagType.NameInCode()}))], so its identity "
                + $"has to be {tagType.FullNameInCode()} or the simple value it wraps, but it is {idType.FullNameInCode()}. "
                + e.InnerException.Message);
        }
    }

    /// <summary>Set the stream's id onto the aggregate's identity member, when it has a writable one.</summary>
    internal static void TrySetIdentity(object aggregate, object streamId)
    {
        switch (FindIdMember(aggregate.GetType()))
        {
            case PropertyInfo { CanWrite: true } property when identityValue(property.PropertyType, streamId) is { } value:
                property.SetValue(aggregate, value);
                break;
            case FieldInfo { IsInitOnly: false } field when identityValue(field.FieldType, streamId) is { } value:
                field.SetValue(aggregate, value);
                break;
        }
    }

    /// <summary>
    /// The identity an aggregate's stored snapshot is keyed on for a stream: the stream id itself, or the
    /// stream id wrapped in the aggregate's strong-typed identity.
    /// </summary>
    internal static object DocumentIdFor(Type aggregateType, object streamId)
    {
        var idType = FindIdMember(aggregateType) switch
        {
            PropertyInfo property => property.PropertyType,
            FieldInfo field => field.FieldType,
            _ => null
        };

        return idType is null ? streamId : identityValue(idType, streamId) ?? streamId;
    }

    /// <summary>
    /// The Guid or string stream id inside <paramref name="id"/>: the id itself, or the single value of a
    /// strong-typed identity wrapper.
    /// </summary>
    internal static bool TryUnwrap(object id, out object streamId)
    {
        if (id is Guid or string)
        {
            streamId = id;
            return true;
        }

        if (tryValueType(id.GetType(), out var valueType)
            && valueType.ValueProperty.GetValue(id) is { } inner and (Guid or string))
        {
            streamId = inner;
            return true;
        }

        streamId = default!;
        return false;
    }

    private static object? identityValue(Type memberType, object streamId)
    {
        if (memberType.IsInstanceOfType(streamId)) return streamId;

        var target = Nullable.GetUnderlyingType(memberType) ?? memberType;
        if (!tryValueType(target, out var valueType) || valueType.SimpleType != streamId.GetType()) return null;

        return valueType.Ctor is not null
            ? valueType.Ctor.Invoke([streamId])
            : valueType.Builder!.Invoke(null, [streamId]);
    }

    private static bool tryValueType(Type type, out ValueTypeInfo valueType)
    {
        valueType = default!;
        if (type.IsPrimitive || type == typeof(string) || type == typeof(Guid) || type.IsEnum) return false;

        try
        {
            valueType = ValueTypeInfo.ForType(type);
            return valueType.SimpleType == typeof(Guid) || valueType.SimpleType == typeof(string)
                   || valueType.SimpleType == typeof(int) || valueType.SimpleType == typeof(long);
        }
        catch (Exception)
        {
            return false;
        }
    }
}
