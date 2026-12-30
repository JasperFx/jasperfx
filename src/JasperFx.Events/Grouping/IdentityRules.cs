using JasperFx.Events.Tags;
using System.Diagnostics.CodeAnalysis;
using JasperFx.Core.Reflection;
using JasperFx.Events.Projections;
using JasperFx.Events.Projections.Composite;

namespace JasperFx.Events.Grouping;

// marten#6003: the declared grouping rules whose identity can be found again from the identity alone, and the record
// of every rule a slicer was given, so the projection can say how it finds one identity's events.
[UnconditionalSuppressMessage("Trimming", "IL2087:DynamicallyAccessedMembers",
    Justification = "TId and TTag are a projection's identity and tag types, preserved where the projection is registered.")]
[UnconditionalSuppressMessage("Trimming", "IL2026:RequiresUnreferencedCode",
    Justification = "TId and TTag are a projection's identity and tag types, preserved where the projection is registered.")]
internal static class IdentityRules
{
    // IdentityFromStream<TEvent>(): the event's stream id or key, a strong-typed identifier wrapped
    public static Action<IReadOnlyList<IEvent>, IEventGrouping<TId>> FromStream<TEvent, TId>() where TId : notnull
    {
        var identity = IEvent.CreateAggregateIdentitySource<TId>();

        return (events, grouping) =>
        {
            foreach (var @event in events)
            {
                if (@event.Data is TEvent) grouping.AddEvent(identity(@event), @event);
            }
        };
    }

    // IdentityFromTag<TTag>(): every stored tag of type TTag on the event, as the identity
    public static Action<IReadOnlyList<IEvent>, IEventGrouping<TId>> FromTag<TTag, TId>() where TId : notnull
        where TTag : notnull
    {
        var convert = tagToIdentity<TTag, TId>();

        return (events, grouping) =>
        {
            foreach (var @event in events)
            {
                if (@event.Tags is not { Count: > 0 } tags) continue;

                TId? first = default;
                List<TId>? more = null;
                var any = false;
                foreach (var tag in tags)
                {
                    if (tag.TagType != typeof(TTag)) continue;

                    var id = convert((TTag)tag.Value);
                    if (!any)
                    {
                        first = id;
                        any = true;
                    }
                    else if (!id.Equals(first) && (more == null || !more.Contains(id)))
                    {
                        (more ??= new()).Add(id);
                    }
                }

                if (!any) continue;

                grouping.AddEvent(first!, @event);
                if (more == null) continue;

                foreach (var id in more) grouping.AddEvent(id, @event);
            }
        };
    }

    private static Func<TTag, TId> tagToIdentity<TTag, TId>() where TTag : notnull where TId : notnull
    {
        if (typeof(TTag) == typeof(TId)) return tag => (TId)(object)tag;

        if (TagValueCodec.TryResolveWrapper(typeof(TTag), out var info) &&
            info.SimpleType == typeof(TId))
        {
            return tag => (TId)StrongTypedIdResolver.Unwrap(info, tag);
        }

        throw new InvalidProjectionException(
            $"IdentityFromTag<{typeof(TTag).FullNameInCode()}>() needs the projection's identity to be {typeof(TTag).FullNameInCode()} or the simple type it wraps, but it is {typeof(TId).FullNameInCode()}");
    }
}

/// <summary>
/// marten#6003: what a slicer knows about how it groups, enough to classify the projection.
/// </summary>
internal sealed class IdentityRuleLog
{
    private readonly List<(IdentityAccessClass Class, string Rule)> _rules = new();

    // jasperfx#1573: the places in _rules of the rules for what other members of a composite hand over
    private readonly List<int> _upstream = new();

    /// <summary>Does any rule only take what other members of a composite hand over, such as <c>Updated&lt;T&gt;</c>?</summary>
    public bool HasUpstreamRules => _upstream.Count > 0;

    /// <summary>Do all of them?</summary>
    public bool HasOnlyUpstreamRules => _upstream.Count > 0 && _upstream.Count == _rules.Count;

    // jasperfx#1264: the scan-only rules that are Identity()/Identities() delegates, as opposed to custom groupings
    private int _delegates;
    private readonly List<Type> _tagTypes = new();

    /// <summary>Is any rule <c>IdentityFromStream</c>?</summary>
    public bool HasStreamRules => _rules.Any(x => x.Class == IdentityAccessClass.Stream);

    /// <summary>The tag types of the <c>IdentityFromTag</c> rules.</summary>
    public IReadOnlyList<Type> TagTypes => _tagTypes;

    // jasperfx#1575: the same rules by kind and subject, for a projection's definition. The subject is the event
    // type of an Identity, Identities or IdentityFromStream rule, the tag type of IdentityFromTag, and the grouper
    // type of a custom grouping (null for a lambda).
    private readonly List<(string Kind, Type? Subject)> _declared = new();

    /// <summary>Every rule by kind (<c>Identity</c>, <c>IdentityFromStream</c>, ...) and subject type.</summary>
    public IReadOnlyList<(string Kind, Type? Subject)> Declared => _declared;

    // jasperfx#1571: the types whose code decides who gets an event: a grouper, or the class a delegate was written in.
    // Null for a delegate that no class declares.
    private readonly List<Type?> _code = new();

    /// <summary>The types that hold the code of the grouping rules.</summary>
    public IReadOnlyList<Type?> Code => _code;

    /// <summary>A delegate that takes part in the grouping: an identity, a grouping or a fan-out.</summary>
    public void WrittenIn(Delegate code) => _code.Add(code.Method.DeclaringType);

    public void Stream(Type eventType)
    {
        _rules.Add((IdentityAccessClass.Stream, $"IdentityFromStream<{eventType.ShortNameInCode()}>()"));
        _declared.Add(("IdentityFromStream", eventType));
    }

    public void Tag(Type tagType)
    {
        _rules.Add((IdentityAccessClass.Tag, $"IdentityFromTag<{tagType.ShortNameInCode()}>()"));
        if (!_tagTypes.Contains(tagType)) _tagTypes.Add(tagType);
        _declared.Add(("IdentityFromTag", tagType));
    }

    /// <summary>An <c>Identity</c> or <c>Identities</c> delegate over <paramref name="eventType" />.</summary>
    public void Delegate(string kind, Type eventType)
    {
        if (UpstreamTypes.Is(eventType)) _upstream.Add(_rules.Count);
        _rules.Add((IdentityAccessClass.ScanOnly, $"{kind}<{eventType.ShortNameInCode()}>(...)"));
        _delegates++;
        _declared.Add((kind, eventType));
    }

    /// <summary>A custom grouping, named like <c>custom grouping (TGrouper)</c>.</summary>
    public void CustomGrouping(string rule, Type? grouperType = null)
    {
        _rules.Add((IdentityAccessClass.ScanOnly, rule));
        _declared.Add(("CustomGrouping", grouperType));
        if (grouperType != null) _code.Add(grouperType);
    }

    public IdentityAccess Classify() => classify(_rules, _delegates);

    /// <summary>jasperfx#1573: the same for the stored events alone.</summary>
    public IdentityAccess ClassifyStored()
        => classify(_rules.Where((_, i) => !_upstream.Contains(i)).ToList(), _delegates - _upstream.Count);

    private static IdentityAccess classify(IReadOnlyList<(IdentityAccessClass Class, string Rule)> rules, int delegates)
    {
        if (rules.Count == 0)
        {
            return IdentityAccess.ScanOnly("The projection has no grouping rules this slicer can see.");
        }

        var scanOnly = rules.Where(x => x.Class == IdentityAccessClass.ScanOnly).Select(x => x.Rule).ToArray();
        if (scanOnly.Length > 0)
        {
            // jasperfx#1264: "X is a delegate, which", "X and Y are delegates, which", "X, Y and Z are delegates, which"
            var subject = sentenceList(scanOnly);
            var what = delegates != scanOnly.Length ? subject
                : scanOnly.Length == 1 ? $"{subject} is a delegate, which"
                : $"{subject} are delegates, which";

            return IdentityAccess.ScanOnly(
                $"{char.ToUpperInvariant(what[0])}{what[1..]} can't be inverted to find one identity's events. Declare the grouping with IdentityFromStream<TEvent>() or IdentityFromTag<TTag>() instead, or turn on the slice index with UseSliceIndex().")
                with { NeedsSliceIndex = true };
        }

        var declared = string.Join(", ", rules.Select(x => x.Rule));
        return rules.Any(x => x.Class == IdentityAccessClass.Tag)
            ? new IdentityAccess(IdentityAccessClass.Tag, $"Every grouping rule is declared by stream or by tag: {declared}.")
            : new IdentityAccess(IdentityAccessClass.Stream, $"Every grouping rule is declared by stream: {declared}.");
    }

    // "A", "A and B", "A, B and C"
    private static string sentenceList(IReadOnlyList<string> items)
        => items.Count == 1 ? items[0] : $"{string.Join(", ", items.Take(items.Count - 1))} and {items[^1]}";
}
