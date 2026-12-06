using JasperFx.Events;
using JasperFx.Events.Tags;
using Shouldly;

namespace EventTests.Tags;

public interface ITypedRuleEvent
{
    Guid Course { get; }
}

public record TypedRuleEnrolled(Guid Course, Guid Student, Guid? Term) : ITypedRuleEvent;

public record TypedRuleDropped(Guid Course) : ITypedRuleEvent;

public record TypedRuleRegistered(Guid Student) : TypedRuleBase(Student);

public abstract record TypedRuleBase(Guid Owner);

/// <summary>A hand-written rule from before jasperfx#1356, implementing only the original members.</summary>
public class LegacyTagRule : IEventTagRule
{
    public string Description => "legacy";

    public IEnumerable<object?> Resolve(object eventData) => [];
}

/// <summary>
/// jasperfx#1356: <c>TagWith&lt;TEvent, TTag&gt;</c> declares the tag type a rule produces, so an Event Model can
/// report it, and tags exactly as the untyped <see cref="EventRegistry.TagWith{TEvent}" /> does.
/// </summary>
public class TypedTagRuleTests
{
    private readonly EventRegistry theRegistry = new();

    private static readonly Guid CourseValue = Guid.NewGuid();
    private static readonly Guid StudentValue = Guid.NewGuid();
    private static readonly Guid TermValue = Guid.NewGuid();

    public TypedTagRuleTests()
    {
        registerTagTypes(theRegistry);
    }

    private static void registerTagTypes(EventRegistry registry)
    {
        registry.RegisterTagType<DcbStudentId, Guid>(x => x.Value, "student");
        registry.RegisterTagType<DcbCourseId, Guid>(x => x.Value, "course");
        registry.RegisterTagType<DcbTermId, Guid>(x => x.Value, "term");
    }

    private IEventTagRule lastRule => theRegistry.TagRules[^1];

    // ---- overload resolution: which overload binds is what TagType reports ----

    [Fact]
    public void one_type_argument_binds_the_untyped_overload_as_before()
    {
        // The call shapes that existed before the typed overloads: arity alone keeps them on the untyped one
        theRegistry.TagWith<TypedRuleEnrolled>(e => new DcbCourseId(e.Course));
        lastRule.TagType.ShouldBeNull();
        lastRule.EventType.ShouldBe(typeof(TypedRuleEnrolled));

        theRegistry.TagWith<TypedRuleEnrolled>(e => e.Term is { } term ? new DcbTermId(term) : null);
        lastRule.TagType.ShouldBeNull();

        theRegistry.TagWith<TypedRuleEnrolled>(_ => null);
        lastRule.TagType.ShouldBeNull();
    }

    [Fact]
    public void two_type_arguments_with_a_reference_tag_type_record_it()
    {
        theRegistry.TagWith<TypedRuleEnrolled, DcbCourseId>(e => new DcbCourseId(e.Course));
        lastRule.TagType.ShouldBe(typeof(DcbCourseId));
        lastRule.EventType.ShouldBe(typeof(TypedRuleEnrolled));

        // Returning null to leave an event untagged still compiles and binds the same overload
        theRegistry.TagWith<TypedRuleEnrolled, DcbStudentId>(e =>
            e.Student == Guid.Empty ? null : new DcbStudentId(e.Student));
        lastRule.TagType.ShouldBe(typeof(DcbStudentId));
    }

    [Fact]
    public void two_type_arguments_with_a_struct_tag_type_record_it()
    {
        theRegistry.TagWith<TypedRuleEnrolled, DcbTermId>(e => new DcbTermId(e.Term ?? Guid.Empty));
        lastRule.TagType.ShouldBe(typeof(DcbTermId));

        theRegistry.TagWith<TypedRuleEnrolled, DcbTermId>(e => e.Term is { } term ? new DcbTermId(term) : null);
        lastRule.TagType.ShouldBe(typeof(DcbTermId));
    }

    [Fact]
    public void no_type_arguments_infer_the_typed_overload_from_the_lambda()
    {
        // The lambda's return type is the better conversion, so the tag type is inferred and recorded
        theRegistry.TagWith((TypedRuleEnrolled e) => new DcbCourseId(e.Course));
        lastRule.TagType.ShouldBe(typeof(DcbCourseId));

        // A struct return type cannot be inferred through Nullable<TTag>, so this stays on the untyped overload
        theRegistry.TagWith((TypedRuleEnrolled e) => new DcbTermId(TermValue));
        lastRule.TagType.ShouldBeNull();

        // A lambda returning object binds the untyped overload: its parameter type is the more specific
        theRegistry.TagWith((TypedRuleEnrolled e) => (object)new DcbCourseId(e.Course));
        lastRule.TagType.ShouldBeNull();
    }

    [Fact]
    public void an_object_tag_type_declares_nothing()
    {
        theRegistry.TagWith<TypedRuleEnrolled, object>(e => new DcbCourseId(e.Course));
        lastRule.TagType.ShouldBeNull();
        theRegistry.TagTypesFromRules(typeof(TypedRuleEnrolled)).ShouldBeEmpty();
    }

    [Fact]
    public void the_store_wide_rule_declares_no_event_or_tag_type()
    {
        theRegistry.TagEventsBy(_ => null);
        lastRule.EventType.ShouldBeNull();
        lastRule.TagType.ShouldBeNull();
    }

    [Fact]
    public void a_hand_written_rule_reports_no_event_or_tag_type()
    {
        IEventTagRule rule = new LegacyTagRule();
        rule.EventType.ShouldBeNull();
        rule.TagType.ShouldBeNull();
    }

    // ---- the query an Event Model reads ----

    [Fact]
    public void tag_types_from_rules_honour_interfaces_and_base_types_in_registration_order()
    {
        theRegistry.TagWith<ITypedRuleEvent, DcbCourseId>(e => new DcbCourseId(e.Course));
        theRegistry.TagWith<TypedRuleEnrolled, DcbTermId>(e => e.Term is { } term ? new DcbTermId(term) : null);
        theRegistry.TagWith<TypedRuleEnrolled, DcbCourseId>(e => new DcbCourseId(e.Course));
        theRegistry.TagWith<TypedRuleBase, DcbStudentId>(e => new DcbStudentId(e.Owner));

        // The untyped and store-wide rules can't say what they add, so they are not listed
        theRegistry.TagWith<TypedRuleEnrolled>(e => new DcbStudentId(e.Student));
        theRegistry.TagEventsBy(data => data is TypedRuleEnrolled e ? [new DcbStudentId(e.Student)] : null);

        // Interface rule first, each tag type once
        theRegistry.TagTypesFromRules(typeof(TypedRuleEnrolled)).ShouldBe([typeof(DcbCourseId), typeof(DcbTermId)]);
        theRegistry.TagTypesFromRules(typeof(TypedRuleDropped)).ShouldBe([typeof(DcbCourseId)]);

        // A rule declared on a base type reaches the derived event
        theRegistry.TagTypesFromRules(typeof(TypedRuleRegistered)).ShouldBe([typeof(DcbStudentId)]);

        theRegistry.TagTypesFromRules(typeof(DcbPlainEvent)).ShouldBeEmpty();
    }

    [Fact]
    public void tag_types_from_rules_is_empty_without_rules()
    {
        theRegistry.TagTypesFromRules(typeof(TypedRuleEnrolled)).ShouldBeEmpty();
    }

    // ---- runtime tagging is unchanged ----

    private static IReadOnlyList<EventTag>? tagsOf(Action<EventRegistry> rules, object data)
    {
        var registry = new EventRegistry();
        registerTagTypes(registry);
        rules(registry);
        return registry.BuildEvent(data).Tags;
    }

    [Fact]
    public void a_typed_rule_tags_exactly_like_an_untyped_one()
    {
        Action<EventRegistry> untyped = r =>
        {
            r.TagWith<ITypedRuleEvent>(e => new DcbCourseId(e.Course));
            r.TagWith<TypedRuleEnrolled>(e => e.Term is { } term ? new DcbTermId(term) : null);
            r.TagWith<TypedRuleBase>(e => new DcbStudentId(e.Owner));
        };

        Action<EventRegistry> typed = r =>
        {
            r.TagWith<ITypedRuleEvent, DcbCourseId>(e => new DcbCourseId(e.Course));
            r.TagWith<TypedRuleEnrolled, DcbTermId>(e => e.Term is { } term ? new DcbTermId(term) : null);
            r.TagWith<TypedRuleBase, DcbStudentId>(e => new DcbStudentId(e.Owner));
        };

        object[] events =
        [
            new TypedRuleEnrolled(CourseValue, StudentValue, TermValue),
            new TypedRuleEnrolled(CourseValue, StudentValue, null),
            new TypedRuleDropped(CourseValue),
            new TypedRuleRegistered(StudentValue),
            new DcbPlainEvent("untouched")
        ];

        foreach (var data in events)
        {
            tagsOf(typed, data).ShouldBe(tagsOf(untyped, data), ignoreOrder: false, customMessage: data.ToString());
        }

        tagsOf(typed, events[0]).ShouldBe([
            new EventTag(typeof(DcbCourseId), new DcbCourseId(CourseValue)),
            new EventTag(typeof(DcbTermId), new DcbTermId(TermValue))
        ]);

        // The struct rule returned null for the event without a term
        tagsOf(typed, events[1]).ShouldBe([new EventTag(typeof(DcbCourseId), new DcbCourseId(CourseValue))]);
        tagsOf(typed, events[4]).ShouldBeNull();
    }

    [Fact]
    public void an_explicit_tag_still_wins_over_a_typed_rule()
    {
        var claimed = new DcbCourseId(Guid.NewGuid());
        theRegistry.TagWith<ITypedRuleEvent, DcbCourseId>(e => new DcbCourseId(e.Course));

        var e = new Event<TypedRuleDropped>(new TypedRuleDropped(CourseValue));
        e.WithTag(claimed);

        theRegistry.ApplyEventTags(e);
        e.Tags.ShouldBe([new EventTag(typeof(DcbCourseId), claimed)]);
    }

    [Fact]
    public void a_typed_rule_producing_an_unregistered_tag_type_throws_as_the_untyped_one_does()
    {
        theRegistry.TagWith<DcbPlainEvent, DcbUnregisteredId>(_ => new DcbUnregisteredId(Guid.NewGuid()));

        var ex = Should.Throw<InvalidOperationException>(() => theRegistry.BuildEvent(new DcbPlainEvent("x")));
        ex.Message.ShouldContain("not a registered tag type");
        ex.Message.ShouldContain("RegisterTagType<DcbUnregisteredId>()");
    }
}
