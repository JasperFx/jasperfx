using System.Diagnostics.CodeAnalysis;
using JasperFx.Core.Reflection;
using JasperFx.Events.Aggregation;
using JasperFx.Events.Projections;
using JasperFx.Events.Tags;
using Microsoft.Extensions.Logging;

namespace JasperFx.Events;

// jasperfx#1526: lifted from the three copies of EventGraph.TagTypes.cs in Marten (marten#6331), Polecat (polecat#1237)
// and Fisher (fisher#776). A tag table keeps a tag's inner value in a column of that value's type, so only the inner
// types a store can map are usable, and anything else is refused where it is registered rather than when the store
// builds its schema. The stores' own public members (RegisterTagType hiding these, the static SupportedTagValueTypes and
// IsSupportedTagValueType) stay as forwarding members until a major version.
public partial class EventRegistry
{
    /// <summary>
    ///     The inner value types a DCB tag registered with this registry may wrap. Defaults to the shared list,
    ///     <see cref="TagValueCodec.SupportedValueTypes" />: <see cref="string" />, <see cref="Guid" />, <see cref="int" />,
    ///     <see cref="long" />, <see cref="short" /> and <see cref="DateOnly" />.
    /// </summary>
    /// <remarks>
    ///     A store whose tag tables can hold fewer types (or, with a codec of its own, more) overrides this. It is what
    ///     <see cref="CanStoreTagValueType" /> checks by default and what <see cref="UnsupportedTagValueTypeMessage" />
    ///     lists, so overriding it alone keeps the check and the message in step.
    /// </remarks>
    public virtual IReadOnlyList<Type> StorableTagValueTypes => TagValueCodec.SupportedValueTypes;

    /// <summary>
    ///     Whether a tag type wrapping <paramref name="valueType" /> can be stored by this store (jasperfx#1526). Every
    ///     <c>RegisterTagType</c> overload, <see cref="DiscoverTagTypesFrom" />, <see cref="ProjectionsForTagDiscovery" />
    ///     and <see cref="AssertTagTypesAreSupported" /> decide through it.
    /// </summary>
    /// <param name="valueType">The tag's inner value type, e.g. <see cref="Guid" /> for <c>record struct TicketId(Guid Value)</c>.</param>
    /// <remarks>
    ///     Defaults to membership of <see cref="StorableTagValueTypes" />. Named apart from the stores' own static
    ///     <c>EventGraph.IsSupportedTagValueType</c>, which stays public until a major version and could not be
    ///     overridden under the same name.
    /// </remarks>
    public virtual bool CanStoreTagValueType(Type valueType)
    {
        ArgumentNullException.ThrowIfNull(valueType);
        return StorableTagValueTypes.Contains(valueType);
    }

    /// <summary>
    ///     The message every refusal of an unsupported tag value type carries: the value type, the tag type and the
    ///     value types this store accepts.
    /// </summary>
    /// <param name="tagType">The strong-typed tag, e.g. <c>BookingMoment</c>.</param>
    /// <param name="valueType">The value it wraps, e.g. <see cref="DateTime" />.</param>
    public virtual string UnsupportedTagValueTypeMessage(Type tagType, Type valueType)
    {
        ArgumentNullException.ThrowIfNull(tagType);
        ArgumentNullException.ThrowIfNull(valueType);

        return $"Unsupported tag value type '{valueType.Name}' for tag type '{tagType.FullNameInCode()}'. "
               + $"Supported types: {string.Join(", ", StorableTagValueTypes.Select(x => x.Name))}. A tag table keeps "
               + "the tag's inner value in a column of that type, so wrap one of them instead.";
    }

    /// <summary>
    ///     Refuses any registered tag type this store can't store (<see cref="CanStoreTagValueType" />), with every
    ///     offending registration in one message. The <c>RegisterTagType</c> overloads already refuse one, so this
    ///     catches a registration made another way, such as a store's own <see cref="AddTagType" />. A store calls it
    ///     when it is built, so the refusal comes then rather than when its schema is built or its first event appended.
    /// </summary>
    /// <exception cref="InvalidOperationException">At least one registered tag type wraps an unsupported value.</exception>
    public void AssertTagTypesAreSupported()
    {
        var messages = TagTypes
            .Where(x => !CanStoreTagValueType(x.SimpleType))
            .Select(x => UnsupportedTagValueTypeMessage(x.TagType, x.SimpleType))
            .ToList();

        if (messages.Count > 0)
        {
            throw new InvalidOperationException(string.Join(System.Environment.NewLine, messages));
        }
    }

    /// <summary>
    ///     The projections whose identity <see cref="DiscoverTagTypesFrom" /> may register as a tag type. A projection
    ///     whose identity wraps a value this store can't keep in a tag table is left out and logged as a warning, the
    ///     way discovery treats any other identity it can't register: an application should not fail to start over a
    ///     DCB tag it may never use (marten#5649).
    /// </summary>
    /// <param name="projections">The store's projections, typically <c>ProjectionGraph.All</c>. A projection wrapper is looked through.</param>
    /// <param name="logger">Where a projection left out is reported. Null logs nothing.</param>
    /// <remarks>
    ///     <see cref="DiscoverTagTypesFrom" /> applies the same rule itself since jasperfx#1526, so passing its input
    ///     through this first is no longer needed. It stays for the stores that call it, and for a caller that wants the
    ///     filtered list.
    /// </remarks>
    [UnconditionalSuppressMessage("Trimming", "IL2026:RequiresUnreferencedCode",
        Justification = "ValueTypeInfo reflects over the projection's identity type, as discovery itself does. A failure leaves the projection to discovery, which tolerates and logs it.")]
    public IEnumerable<object> ProjectionsForTagDiscovery(IEnumerable<object> projections, ILogger? logger)
    {
        ArgumentNullException.ThrowIfNull(projections);

        foreach (var projection in projections)
        {
            var inner = projection is IProjectionWrapper wrapper ? wrapper.InnerProjection : projection;
            var identityType = (inner as IAggregateProjection)?.IdentityType;

            if (identityType != null && FindTagType(identityType) == null
                                     && tryFindTagValueType(identityType, out var valueType)
                                     && valueType != identityType
                                     && !CanStoreTagValueType(valueType))
            {
                logUnstorableIdentity(logger, identityType, inner, valueType);
                continue;
            }

            yield return projection;
        }
    }

    private void logUnstorableIdentity(ILogger? logger, Type identityType, object projection, Type valueType)
    {
        logger?.LogWarning(
            "The identity type {IdentityType} of projection {Projection} is not registered as an event tag type. {Reason}",
            identityType.FullNameInCode(), projection.GetType().FullNameInCode(),
            UnsupportedTagValueTypeMessage(identityType, valueType));
    }

    private ITagTypeRegistration assertStorable(ITagTypeRegistration registration)
    {
        if (!CanStoreTagValueType(registration.SimpleType))
        {
            throw new InvalidOperationException(
                UnsupportedTagValueTypeMessage(registration.TagType, registration.SimpleType));
        }

        return registration;
    }

    // Anything ValueTypeInfo can't read is not this check's to report: registration and discovery say so in their own
    // words.
    [RequiresUnreferencedCode(TagTypeInferenceUnreferencedCode)]
    private bool tryFindTagValueType(Type tagType, [NotNullWhen(true)] out Type? valueType)
    {
        if (CanStoreTagValueType(tagType))
        {
            valueType = tagType;
            return true;
        }

        try
        {
            valueType = ValueTypeInfo.ForType(tagType).SimpleType;
            return true;
        }
        catch (Exception)
        {
            valueType = null;
            return false;
        }
    }
}
