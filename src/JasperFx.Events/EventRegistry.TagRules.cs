using JasperFx.Core.Reflection;
using JasperFx.Events.Tags;

namespace JasperFx.Events;

public partial class EventRegistry
{
    private readonly List<IEventTagRule> _tagRules = new();

    /// <summary>
    ///     Whether <see cref="ApplyEventTags" /> refuses a tag of a type this registry never registered. True for every
    ///     store; false only for a registry with no store behind it, such as <see cref="StubEventStream{T}" />'s
    ///     default, where there is nothing to register a tag type with and nothing that could drop the tag.
    /// </summary>
    internal bool RefusesUnregisteredTagTypes { get; init; } = true;

    /// <summary>
    ///     Derive a DCB tag from an event's own data, for every event appended through this store.
    ///     <para>
    ///         <see cref="EventTagInference" /> can only find a tag when the event exposes a property whose
    ///         <i>type</i> is the tag type, and it only runs on the <c>IEventBoundary</c> path. A rule closes both
    ///         gaps: it works for an event that names its identifiers as primitives, and it applies wherever the
    ///         event is built -- ordinary appends, <c>StartStream</c>, aggregate handlers and bulk inserts alike.
    ///     </para>
    ///     <para>
    ///         Return <c>null</c> to leave an event untagged. A rule declared on a base type or interface applies
    ///         to every event assignable to it, and several rules may contribute different tag types to one event.
    ///         A tag type already present on the event is left alone, so a rule never fights an explicit
    ///         <c>WithTag</c> call or a <see cref="DcbTagAttribute" /> member. A rule that produces a tag type that
    ///         is not registered throws when the event is built.
    ///     </para>
    ///     <para>
    ///         Lifted from Marten into JasperFx.Events (jasperfx#1343). A store applies the rules by calling
    ///         <see cref="ApplyEventTags" /> from its <see cref="BuildEvent" />.
    ///     </para>
    ///     <para>
    ///         The rule returns <see cref="object" />, so nothing can tell which tag type it adds without running it,
    ///         and an Event Model can't report its tag. Prefer the typed <c>TagWith&lt;TEvent, TTag&gt;</c>, which
    ///         declares the tag type and tags exactly the same way (jasperfx#1356).
    ///     </para>
    /// </summary>
    /// <example>
    ///     <code>
    ///     opts.Events.RegisterTagType&lt;InvoiceId&gt;("invoice");
    ///     opts.Events.TagWith&lt;InvoiceCreated&gt;(e =&gt; new InvoiceId(e.Invoice));
    ///     </code>
    /// </example>
    public void TagWith<TEvent>(Func<TEvent, object?> rule) where TEvent : notnull
    {
        ArgumentNullException.ThrowIfNull(rule);
        _tagRules.Add(new EventTagRule<TEvent>(rule));
    }

    /// <summary>
    ///     Derive a DCB tag of type <typeparamref name="TTag" /> from an event's own data, for every event appended
    ///     through this store. Prefer it to <see cref="TagWith{TEvent}" />: it tags exactly the same way, and it also
    ///     records the tag type on the rule (<see cref="IEventTagRule.TagType" />), so an Event Model can report the
    ///     tag and <see cref="TagTypesFromRules" /> can list it without running the rule (jasperfx#1356).
    ///     <para>
    ///         Return <c>null</c> to leave an event untagged. Everything else -- base types and interfaces, several
    ///         rules on one event, a tag type already on the event, an unregistered tag type -- behaves as it does
    ///         for <see cref="TagWith{TEvent}" />. This overload is for a reference-type tag; a
    ///         <see langword="struct" /> tag type binds to its <see cref="Nullable{T}" /> sibling.
    ///     </para>
    /// </summary>
    /// <example>
    ///     <code>
    ///     opts.Events.RegisterTagType&lt;InvoiceId&gt;("invoice");
    ///     opts.Events.TagWith&lt;InvoiceCreated, InvoiceId&gt;(e =&gt; new InvoiceId(e.Invoice));
    ///     </code>
    /// </example>
    public void TagWith<TEvent, TTag>(Func<TEvent, TTag?> rule) where TEvent : notnull where TTag : class
    {
        ArgumentNullException.ThrowIfNull(rule);
        _tagRules.Add(new EventTagRule<TEvent>(rule, declaredTagType<TTag>()));
    }

    /// <summary>
    ///     Derive a DCB tag of the <see langword="struct" /> type <typeparamref name="TTag" /> from an event's own
    ///     data, recording the tag type on the rule exactly as the reference-type overload does (jasperfx#1356).
    ///     Return <c>null</c> to leave an event untagged.
    /// </summary>
    /// <example>
    ///     <code>
    ///     opts.Events.RegisterTagType&lt;TermId&gt;("term");
    ///     opts.Events.TagWith&lt;CourseScheduled, TermId&gt;(e =&gt; e.Term is { } term ? new TermId(term) : null);
    ///     </code>
    /// </example>
    public void TagWith<TEvent, TTag>(Func<TEvent, TTag?> rule) where TEvent : notnull where TTag : struct
    {
        ArgumentNullException.ThrowIfNull(rule);
        _tagRules.Add(new EventTagRule<TEvent>(e => rule(e), typeof(TTag)));
    }

    // TagWith<TEvent, object> declares nothing a reader could use, so it reports like the untyped rule
    private static Type? declaredTagType<TTag>() => typeof(TTag) == typeof(object) ? null : typeof(TTag);

    /// <summary>
    ///     The tag types the tag rules declared with <c>TagWith&lt;TEvent, TTag&gt;</c> add to
    ///     <paramref name="eventType" />, in registration order, each once: every typed rule whose event type
    ///     <paramref name="eventType" /> is assignable to, so a rule declared on a base type or an interface counts
    ///     (jasperfx#1356). What an Event Model reports as the event's rule tags, beside
    ///     <see cref="DcbTagMembers.TagTypesOf" /> for its <see cref="DcbTagAttribute" /> members.
    /// </summary>
    /// <remarks>
    ///     A rule registered with the untyped <see cref="TagWith{TEvent}" /> or with <see cref="TagEventsBy" />
    ///     returns <see cref="object" />, so nothing can say which tag type it adds without running it, and it is
    ///     not listed. A typed rule may still return null for a particular event, so a listed tag type is one the
    ///     event <i>can</i> carry.
    /// </remarks>
    public IReadOnlyList<Type> TagTypesFromRules(Type eventType)
    {
        ArgumentNullException.ThrowIfNull(eventType);

        List<Type>? tagTypes = null;
        for (var i = 0; i < _tagRules.Count; i++)
        {
            var rule = _tagRules[i];
            if (rule.TagType is not { } tagType || rule.EventType is not { } ruleEventType) continue;
            if (!ruleEventType.IsAssignableFrom(eventType)) continue;

            tagTypes ??= new List<Type>();
            if (!tagTypes.Contains(tagType)) tagTypes.Add(tagType);
        }

        return tagTypes ?? (IReadOnlyList<Type>)Array.Empty<Type>();
    }

    /// <summary>
    ///     Derive every DCB tag an event carries from one store-wide rule, for an application that already owns a
    ///     single place that knows what an event is about. Return null or an empty sequence for an event with no
    ///     tags. Composes with <see cref="TagWith{TEvent}" /> exactly as a second rule would.
    /// </summary>
    /// <example>
    ///     <code>
    ///     opts.Events.TagEventsBy(data =&gt; data switch
    ///     {
    ///         LineInvoiced e =&gt; [new InvoiceId(e.Invoice), new LineId(e.Line)],
    ///         IInvoiceEvent e =&gt; [new InvoiceId(e.Invoice)],
    ///         _ =&gt; []
    ///     });
    ///     </code>
    /// </example>
    public void TagEventsBy(Func<object, IEnumerable<object>?> tagger)
    {
        ArgumentNullException.ThrowIfNull(tagger);
        _tagRules.Add(new StoreWideEventTagRule(tagger));
    }

    /// <summary>
    ///     The registered tag rules, in registration order. See <see cref="TagWith{TEvent}" /> and
    ///     <see cref="TagEventsBy" />.
    /// </summary>
    public IReadOnlyList<IEventTagRule> TagRules => _tagRules;

    /// <summary>
    ///     Add every tag an event derives from its own data, and refuse a tag the store could not store (jasperfx#1342,
    ///     jasperfx#1343). The one place every tag source is applied: <see cref="BuildEvent" /> calls it, and a store
    ///     that overrides <see cref="BuildEvent" /> calls it on the event it built, for new data and for an already
    ///     built <see cref="IEvent" /> alike.
    /// </summary>
    /// <remarks>
    ///     <para>In order, each source leaving alone a tag type already on the event:</para>
    ///     <list type="number">
    ///         <item>
    ///             Tags already on the event, from <c>WithTag</c>. Each must be of a registered tag type, or this
    ///             throws: a tag the store does not know is otherwise dropped on write, which leaves a projection that
    ///             groups by it building from the in-memory tag inline and from nothing async (marten#6226).
    ///         </item>
    ///         <item>
    ///             The event type's <see cref="DcbTagAttribute" /> members, base types' first. A member whose value is
    ///             null adds nothing. Two members of one tag type both add their value. Every member's type must be a
    ///             registered tag type, whatever its value, or this throws.
    ///         </item>
    ///         <item>The tag rules, in registration order (<see cref="TagRules" />).</item>
    ///     </list>
    ///     <para>
    ///         Idempotent: building an event that already went through here adds nothing, which matters because a
    ///         boundary's <c>AppendOne</c> and the store's own <c>Append</c> both build it.
    ///     </para>
    /// </remarks>
    /// <exception cref="InvalidOperationException">
    ///     A tag on the event, or one a source would add, is not a registered tag type.
    /// </exception>
    public void ApplyEventTags(IEvent @event)
    {
        ArgumentNullException.ThrowIfNull(@event);

        var data = @event.Data;
        if (data == null) return;

        var existing = @event.Tags;
        var existingCount = existing?.Count ?? 0;

        if (RefusesUnregisteredTagTypes)
        {
            for (var i = 0; i < existingCount; i++)
            {
                assertRegisteredTag(existing![i].TagType, data);
            }
        }

        var members = DcbTagMembers.For(data.GetType());
        if (members.Count > 0)
        {
            applyDcbTagMembers(@event, data, members, existing, existingCount);
        }

        if (_tagRules.Count > 0)
        {
            applyTagRules(@event);
        }
    }

    private void applyDcbTagMembers(IEvent @event, object data, IReadOnlyList<DcbTagMember> members,
        IReadOnlyList<EventTag>? existing, int existingCount)
    {
        for (var m = 0; m < members.Count; m++)
        {
            var member = members[m];

            if (RefusesUnregisteredTagTypes && FindTagType(member.TagType) == null)
            {
                throw new InvalidOperationException(
                    $"[DcbTag] on {member.DeclaringType.FullNameInCode()}.{member.MemberName} names the tag type "
                    + $"{member.TagType.FullNameInCode()}, which is not a registered tag type. A tag the store does not "
                    + "know cannot be stored or queried, so this would silently write nothing. A [DcbTag] member's type is "
                    + "only registered for you when AutoDiscoverTagTypes is on and the event type was known to the store "
                    + "when it started (registered with AddEventType, or handled by a registered projection); "
                    + "otherwise register it when configuring the store:"
                    + $"{System.Environment.NewLine}{System.Environment.NewLine}    {TagTypeRegistration.RegistrationLine(member.TagType, null, null)}");
            }

            var value = member.Read(data);
            if (value == null) continue;

            // Only the tags that were on the event before this source ran win; two members of one tag type are both
            // this source's, and both are added
            if (hasTagType(existing, existingCount, member.TagType)) continue;

            if (hasTag(@event.Tags, member.TagType, value)) continue;

            @event.AddTag(new EventTag(member.TagType, value));
        }
    }

    private void applyTagRules(IEvent @event)
    {
        for (var i = 0; i < _tagRules.Count; i++)
        {
            foreach (var tag in _tagRules[i].Resolve(@event.Data))
            {
                applyRuleTag(@event, _tagRules[i], tag);
            }
        }
    }

    private void applyRuleTag(IEvent @event, IEventTagRule rule, object? tag)
    {
        if (tag == null) return;

        var tagType = tag.GetType();

        // An explicit WithTag wins, and re-building an event that already carries the tag must not add it twice --
        // in Marten's HStore mode a second value of one tag type throws rather than overwriting.
        var tags = @event.Tags;
        if (hasTagType(tags, tags?.Count ?? 0, tagType)) return;

        if (RefusesUnregisteredTagTypes && FindTagType(tagType) == null)
        {
            throw new InvalidOperationException(
                $"The tag rule for '{rule.Description}' produced a tag of type "
                + $"'{tagType.FullName}', which is not a registered tag type. A tag the store does not know "
                + "cannot be stored or queried, so this would silently write nothing. Call "
                + $"RegisterTagType<{tagType.Name}>() when configuring the store.");
        }

        @event.AddTag(new EventTag(tagType, tag));
    }

    private void assertRegisteredTag(Type tagType, object data)
    {
        if (FindTagType(tagType) != null) return;

        throw new InvalidOperationException(
            $"An event of type {data.GetType().FullNameInCode()} is tagged with {tagType.FullNameInCode()}, which is not "
            + "a registered tag type. A tag the store does not know cannot be stored or queried, so the tag would be "
            + "silently dropped on write. Register it when configuring the store:"
            + $"{System.Environment.NewLine}{System.Environment.NewLine}    {TagTypeRegistration.RegistrationLine(tagType, null, null)}");
    }

    private static bool hasTagType(IReadOnlyList<EventTag>? tags, int count, Type tagType)
    {
        for (var i = 0; i < count; i++)
        {
            if (tags![i].TagType == tagType) return true;
        }

        return false;
    }

    private static bool hasTag(IReadOnlyList<EventTag>? tags, Type tagType, object value)
    {
        if (tags == null) return false;

        for (var i = 0; i < tags.Count; i++)
        {
            if (tags[i].TagType == tagType && Equals(tags[i].Value, value)) return true;
        }

        return false;
    }
}
