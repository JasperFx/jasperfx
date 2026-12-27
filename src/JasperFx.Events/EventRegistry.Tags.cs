using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using ImTools;
using JasperFx.Core;
using JasperFx.Core.Reflection;
using JasperFx.Events.Tags;

namespace JasperFx.Events;

public partial class EventRegistry
{
    private const string TagTypeInferenceUnreferencedCode =
        "Discovers the tag type's inner value by reflecting over its members. Under trimming or Native AOT use RegisterTagType<TTag, TInner>(Func<TTag, TInner>), which builds the registration from TagTypeRegistration.FromUnwrapper<TTag, TInner>.";

    private const string TagTypeInferenceDynamicCode =
        "Closes TagTypeRegistration<TTag, TInner> with MakeGenericType. Under Native AOT use RegisterTagType<TTag, TInner>(Func<TTag, TInner>), which builds the registration from TagTypeRegistration.FromUnwrapper<TTag, TInner>.";

    // jasperfx#1413: tag types are registered after bootstrap too (the in-memory store discovers them whenever a
    // projection is added, and appends read them on every tagged event), so both views are copy-on-write: the keyed
    // map for FindTagType and the ordered snapshot for TagTypes, published together under _tagTypeLock. Readers
    // never take the lock.
    private readonly object _tagTypeLock = new();
    private ImHashMap<Type, ITagTypeRegistration> _tagTypesByType = ImHashMap<Type, ITagTypeRegistration>.Empty;
    private ITagTypeRegistration[] _tagTypes = [];

    /// <summary>
    ///     The registered tag types for Dynamic Consistency Boundary support, in registration order. Each read is
    ///     a snapshot that a later registration never changes.
    /// </summary>
    public IReadOnlyList<ITagTypeRegistration> TagTypes => Volatile.Read(ref _tagTypes);

    /// <summary>
    ///     The registration for a tag type, or null when it was never registered.
    /// </summary>
    public ITagTypeRegistration? FindTagType(Type tagType)
    {
        return Volatile.Read(ref _tagTypesByType).TryFind(tagType, out var registration) ? registration : null;
    }

    /// <summary>
    ///     Register a strong-typed identifier as a tag type, with <see cref="DefaultTagTableSuffixFor" />
    ///     naming its table. The first registration of a tag type wins.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    ///     The tag's inner value is not one this store can keep in a tag table (<see cref="CanStoreTagValueType" />,
    ///     jasperfx#1526). Nothing is registered.
    /// </exception>
    [RequiresUnreferencedCode(TagTypeInferenceUnreferencedCode)]
    [RequiresDynamicCode(TagTypeInferenceDynamicCode)]
    public ITagTypeRegistration RegisterTagType<TTag>() where TTag : notnull
    {
        return assertStorable(FindTagType(typeof(TTag)) ?? inferTagType<TTag>(DefaultTagTableSuffixFor(typeof(TTag))));
    }

    /// <summary>
    ///     Register a strong-typed identifier as a tag type with a custom table name suffix. The first
    ///     registration of a tag type wins.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    ///     The tag's inner value is not one this store can keep in a tag table (<see cref="CanStoreTagValueType" />,
    ///     jasperfx#1526). Nothing is registered.
    /// </exception>
    [RequiresUnreferencedCode(TagTypeInferenceUnreferencedCode)]
    [RequiresDynamicCode(TagTypeInferenceDynamicCode)]
    public ITagTypeRegistration RegisterTagType<TTag>(string tableSuffix) where TTag : notnull
    {
        assertUsableTableSuffix(tableSuffix);

        return assertStorable(FindTagType(typeof(TTag))
                              ?? inferTagType<TTag>(tableSuffix ?? DefaultTagTableSuffixFor(typeof(TTag))));
    }

    /// <summary>
    ///     Register a strong-typed identifier as a tag type with an explicit unwrapper, the trim- and
    ///     Native AOT-safe form of <see cref="RegisterTagType{TTag}()" />. Nothing is discovered by
    ///     reflection and no generic type is closed at runtime.
    /// </summary>
    /// <param name="unwrapper">Reads the inner value out of the tag, e.g. <c>x =&gt; x.Value</c></param>
    /// <param name="tableSuffix">
    ///     Table name suffix. <c>null</c> takes <see cref="DefaultTagTableSuffixFor" />, and an empty or
    ///     whitespace suffix is refused.
    /// </param>
    /// <exception cref="InvalidOperationException">
    ///     The tag type is already registered with a different inner type, or <typeparamref name="TInner" /> is not
    ///     one this store can keep in a tag table (<see cref="CanStoreTagValueType" />, jasperfx#1526)
    /// </exception>
    public ITagTypeRegistration RegisterTagType<TTag, TInner>(Func<TTag, TInner> unwrapper, string? tableSuffix = null)
        where TTag : notnull
    {
        ArgumentNullException.ThrowIfNull(unwrapper);
        assertUsableTableSuffix(tableSuffix);

        // jasperfx#1526: refused before anything is added
        if (!CanStoreTagValueType(typeof(TInner)))
        {
            throw new InvalidOperationException(UnsupportedTagValueTypeMessage(typeof(TTag), typeof(TInner)));
        }

        var registration = FindTagType(typeof(TTag))
                           ?? AddTagType(TagTypeRegistration.FromUnwrapper(unwrapper,
                               tableSuffix ?? DefaultTagTableSuffixFor(typeof(TTag))));

        // The first registration of a tag type wins, as it does for the inferring overloads. But a
        // DIFFERENT inner type is a conflicting registration rather than a repeated one, and silently
        // keeping the first would leave the unwrapper this call passed unused -- every tag value would
        // then be read by the other registration's rule. Inference can only ever produce one inner
        // type for a given tag, so a disagreement means one of the two call sites is wrong. Checked after
        // AddTagType too, because a concurrent registration can win between the lookup and the add.
        if (registration.SimpleType != typeof(TInner))
        {
            throw new InvalidOperationException(
                $"The tag type {typeof(TTag).FullNameInCode()} is already registered with the inner type "
                + $"{registration.SimpleType.FullNameInCode()}, so it cannot be registered again with {typeof(TInner).FullNameInCode()}.");
        }

        return registration;
    }

    /// <summary>
    ///     jasperfx#1419: the stream-identity tag types (<see cref="ITagTypeRegistration.AsStreamIdentity" />) whose
    ///     values can't key this store's streams, as messages: a tag wrapping a <see cref="string" /> on a store whose
    ///     streams are keyed by <see cref="Guid" />. Empty when every one fits. A store's startup validation
    ///     (<c>ProjectionGraph.AssertValidity</c>) refuses the configuration when there are any.
    /// </summary>
    /// <remarks>
    ///     A tag wrapping anything but a Guid or a string can't be declared a stream identity in the first place, so
    ///     the store's stream identity is the only thing left to check, and it is only known here.
    /// </remarks>
    public IEnumerable<string> ValidateStreamIdentityTags()
    {
        foreach (var registration in TagTypes)
        {
            if (!registration.IsStreamIdentity) continue;
            if (StreamIdentity == StreamIdentity.AsString || registration.SimpleType == typeof(Guid)) continue;

            yield return
                $"The tag type {registration.TagType.FullNameInCode()} is declared a stream identity, but it wraps "
                + $"{registration.SimpleType.FullNameInCode()} and this store's streams are keyed by Guid. Only a Guid tag "
                + "can be a stream identity here: use StreamIdentity.AsString, or keep it a plain tag and project its "
                + $"documents with SingleTagProjection<TDoc, {registration.TagType.NameInCode()}>.";
        }
    }

    /// <summary>
    ///     The table suffix of a tag type registered without one. It names a table that already exists
    ///     in a deployed store, so like <see cref="AliasFor" /> it stays the store's to decide.
    /// </summary>
    protected virtual string DefaultTagTableSuffixFor(Type tagType)
    {
        return tagType.Name.ToTableAlias();
    }

    /// <summary>
    ///     Add a registration a store built itself, such as one discovered from a projection's identity.
    ///     The first registration of a tag type wins, and is what comes back.
    /// </summary>
    protected ITagTypeRegistration AddTagType(ITagTypeRegistration registration)
    {
        var existing = FindTagType(registration.TagType);
        if (existing != null)
        {
            return existing;
        }

        lock (_tagTypeLock)
        {
            // Again under the lock: two registrations of one tag type racing past the lookup above would
            // otherwise both be added.
            if (_tagTypesByType.TryFind(registration.TagType, out existing))
            {
                return existing;
            }

            Volatile.Write(ref _tagTypes, [.._tagTypes, registration]);
            Volatile.Write(ref _tagTypesByType, _tagTypesByType.AddOrUpdate(registration.TagType, registration));
        }

        return registration;
    }

    [RequiresUnreferencedCode(TagTypeInferenceUnreferencedCode)]
    [RequiresDynamicCode(TagTypeInferenceDynamicCode)]
    private ITagTypeRegistration inferTagType<TTag>(string tableSuffix) where TTag : notnull
    {
        // jasperfx#1526: checked between building the registration and adding it, so a refused one leaves nothing
        // registered
        return AddTagType(assertStorable(CreateTagType(typeof(TTag), tableSuffix, TagTypeRegistration.Create<TTag>,
            RuntimeFeature.IsDynamicCodeSupported)));
    }

    /// <remarks>
    ///     A tag table is named by this suffix after a fixed prefix, so an empty one names a real table
    ///     that every tag type registered that way would share, which is why nothing fails until two of
    ///     them collide. <c>null</c> is the way to ask for the default; "" never meant anything a caller
    ///     wanted.
    /// </remarks>
    private static void assertUsableTableSuffix(string? tableSuffix)
    {
        if (tableSuffix == null)
        {
            return;
        }

        if (tableSuffix.Trim().Length == 0)
        {
            throw new ArgumentException(
                "An empty tag table suffix would name a table every tag type registered that way would share. "
                + "Pass a suffix, or null for the tag type's own name.",
                nameof(tableSuffix));
        }
    }

    /// <remarks>
    ///     <para>
    ///         <see cref="TagTypeRegistration.Create{TTag}" /> reads the inner type with
    ///         <c>ValueTypeInfo</c>, which reflects over the tag's members, and closes
    ///         <c>TagTypeRegistration&lt;TTag, TInner&gt;</c> with <c>MakeGenericType</c>. A Native AOT image
    ///         has no code for that instantiation, and a trimmed one may have lost the tag's members. Neither
    ///         failure says that the fix is one registration call, and the
    ///         <c>[RequiresDynamicCode]</c>/<c>[RequiresUnreferencedCode]</c> annotations only reach an
    ///         application that is itself AOT-analyzed, which a store configured from inside a library is not.
    ///     </para>
    ///     <para>
    ///         The two halves are gated differently on purpose.
    ///         <see cref="NotSupportedException" />/<see cref="MissingMethodException" /> mean the generic
    ///         could not be closed, which only happens with no JIT, so they are reinterpreted only when
    ///         <paramref name="canEmit" /> is false. <see cref="InvalidValueTypeException" /> is
    ///         <i>ambiguous</i>: the tag may genuinely not be a single-value wrapper, or its members may
    ///         have been trimmed away, and no runtime flag separates those two, because a trimmed
    ///         non-AOT image still has dynamic code. It is reinterpreted either way, with a message that
    ///         covers both readings, because the explicit overload is the answer to both.
    ///     </para>
    ///     <para>
    ///         <paramref name="create" /> and <paramref name="canEmit" /> are parameters so that a JIT test
    ///         can exercise the native branch. A guard reachable only by publishing natively is a guard
    ///         nothing checks.
    ///     </para>
    /// </remarks>
    internal static ITagTypeRegistration CreateTagType(Type tagType, string? tableSuffix,
        Func<string?, ITagTypeRegistration> create, bool canEmit)
    {
        try
        {
            return create(tableSuffix);
        }
        catch (InvalidValueTypeException e)
        {
            throw new InvalidOperationException(
                $"The tag type {tagType.FullNameInCode()} could not be read as a strong-typed identifier. Either it is not a "
                + "single-value wrapper, or this image was trimmed and has lost the members that say so. Naming the inner "
                + $"type and how to read it needs neither:{System.Environment.NewLine}{System.Environment.NewLine}"
                + $"    {TagTypeRegistration.RegistrationLine(tagType, tableSuffix, null)}{System.Environment.NewLine}{System.Environment.NewLine}"
                + "The unwrapper replaces reflecting over the tag's members, and naming the inner type closes the generic at "
                + "compile time. The overload works the same under a JIT.",
                e);
        }
        catch (Exception e) when (!canEmit && e is NotSupportedException or MissingMethodException)
        {
            throw new InvalidOperationException(
                $"The tag type {tagType.FullNameInCode()} could not be registered by inference, and this is a Native AOT image, "
                + $"which cannot close TagTypeRegistration<,> over it at runtime. Register it with its inner type and unwrapper instead:{System.Environment.NewLine}{System.Environment.NewLine}"
                + $"    {TagTypeRegistration.RegistrationLine(tagType, tableSuffix, null)}{System.Environment.NewLine}{System.Environment.NewLine}"
                + "Naming the inner type is what closes the generic at compile time. The overload works the same under a JIT.",
                e);
        }
    }
}
