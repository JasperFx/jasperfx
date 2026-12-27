using System.Text.Json.Serialization;

namespace JasperFx.Events.EventModeling;

/// <summary>
/// What a generated specification's status is (jasperfx#1300): normal, or what makes it pending. Mirrors
/// Bobcat's <c>ScenarioStatus</c> member for member.
/// </summary>
/// <remarks>
/// Goes over the wire as an integer under the STJ defaults, so append new members; never renumber.
/// </remarks>
public enum SpecificationStatus
{
    /// <summary>An ordinary example.</summary>
    Normal = 0,

    /// <summary>The slice is not ready to be specified (a board's <c>Blocked</c>): the specification is written skipped.</summary>
    Pending = 1,

    /// <summary>The slice documents rather than specifies (a board's <c>Informational</c>): written skipped, and says why.</summary>
    Informational = 2,
}

/// <summary>
/// One example as a specification states it (jasperfx#1300): what is given, the one act, and the outcomes,
/// each typed by what it is rather than by the element kind it names. The optional
/// <see cref="SpecificationDescriptor.Body"/>, so a console can draw a declared slice's examples before
/// any spec file exists, and an export of the model loses nothing a board said.
/// </summary>
/// <remarks>
/// <para>
/// <b>A projection of Bobcat's scenario model, not a redesign.</b> Bobcat's <c>ScenarioModel</c> (bobcat#846)
/// is the record every board reader lowers to; this is the same record on the descriptor, member for member
/// where it can be, so the mapping between them is one-to-one and never a guess. The identity and the slice
/// binding live on the <see cref="SpecificationDescriptor"/> that carries the body, so they are not repeated here.
/// </para>
/// <para>
/// <b>Plain data, no behaviour.</b> Values are text, as the board gives them: <c>NULL</c>, <c>EMPTY</c> and
/// relative times mean what they mean everywhere else, and nothing here reads them. Every collection member
/// is never null, whatever the payload omitted (jasperfx#807), except <see cref="ConcurrentEvents"/>, which is null
/// when there are none so that a body without them goes on the wire exactly as before it existed.
/// </para>
/// <para>
/// <b>Never a disagreement.</b> A body is an example, not a claim about the system, so the merge never raises
/// a <see cref="HotspotOrigin.SourceDisagreement"/> over one: a body on the <see cref="EventModelProvenance.Specified"/>
/// rung replaces one on the <see cref="EventModelProvenance.Declared"/> rung, and an entry with no body takes the
/// other side's for the same identity.
/// </para>
/// </remarks>
public sealed record SpecificationBody
{
    internal static readonly IReadOnlyDictionary<string, string> NoValues = new Dictionary<string, string>();

    private IReadOnlyList<GivenEventDescriptor> _givenEvents = [];
    private IReadOnlyList<ContextReadModelDescriptor> _context = [];
    private IReadOnlyList<GivenEventDescriptor>? _concurrentEvents;
    private IReadOnlyList<SpecificationOutcomeDescriptor> _outcomes = [];

    // ---- status -------------------------------------------------------------------------------

    /// <summary>Normal, or what makes a generated specification pending.</summary>
    public SpecificationStatus Status { get; init; } = SpecificationStatus.Normal;

    /// <summary>The rule the example illustrates, when the source names one (a dcb.events rule, an ESDM invariant). Null when none.</summary>
    public string? Rule { get; init; }

    /// <summary>Background the source could not say with steps (an EM Spec <c>contextNote</c>); a comment, never a step.</summary>
    public string? Note { get; init; }

    // ---- givens -------------------------------------------------------------------------------

    /// <summary>Prior events, oldest first. Never null.</summary>
    public IReadOnlyList<GivenEventDescriptor> GivenEvents
    {
        get => _givenEvents;
        init => _givenEvents = value ?? [];
    }

    /// <summary>The read models the act decides against (an EM Spec <c>context</c>). Never null.</summary>
    public IReadOnlyList<ContextReadModelDescriptor> Context
    {
        get => _context;
        init => _context = value ?? [];
    }

    /// <summary>
    /// Events another writer saves while the act runs, after the act has read and before it saves (jasperfx#1547):
    /// Bobcat's <c>WhileActing(...)</c>, or <c>WhileActingOn&lt;TAggregate&gt;(id, ...)</c> with the stream in
    /// <see cref="GivenEventDescriptor.Stream"/>. Null when there are none, never an empty list.
    /// </summary>
    /// <remarks>
    /// Not <see cref="GivenEvents"/>: an event there is saved before the act starts, so the act sees it, which is
    /// another example. An example such as "the second of two commissions at the same instant is refused" needs
    /// the act to read without it and then meet it when it saves.
    /// <para>
    /// Left off the wire when null, so a body without concurrent events serializes byte for byte as it did before
    /// this member existed; consumers pin that JSON.
    /// </para>
    /// </remarks>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<GivenEventDescriptor>? ConcurrentEvents
    {
        get => _concurrentEvents;
        init => _concurrentEvents = value is { Count: > 0 } ? value : null;
    }

    /// <summary>The clock the act runs under, as the source wrote it, when it says. Null otherwise.</summary>
    public string? Clock { get; init; }

    /// <summary>The tenant, when the source says. Null otherwise.</summary>
    public string? Tenant { get; init; }

    /// <summary>Who acts, when the board names exactly one actor. Null otherwise.</summary>
    public string? Actor { get; init; }

    // ---- the act ------------------------------------------------------------------------------

    /// <summary>The one act, or null for an example that only asserts how events project (a view's given/then).</summary>
    public SpecificationActDescriptor? Act { get; init; }

    // ---- outcomes -----------------------------------------------------------------------------

    /// <summary>What the example expects after the act, in the order the source states them. Never null.</summary>
    public IReadOnlyList<SpecificationOutcomeDescriptor> Outcomes
    {
        get => _outcomes;
        init => _outcomes = value ?? [];
    }

    /// <summary>Whether the example expects a refusal.</summary>
    [JsonIgnore]
    public bool Refuses => Outcomes.Any(x => x.Kind == SpecificationOutcomeKind.Refusal);

    /// <summary>Whether the body says nothing at all: no givens, no concurrent events, no act, no outcomes.</summary>
    [JsonIgnore]
    public bool IsEmpty => GivenEvents.Count == 0 && ConcurrentEvents is null && Context.Count == 0 && Act is null
                           && Outcomes.Count == 0 && Clock is null && Tenant is null && Actor is null;
}

/// <summary>
/// A prior event in a specification body (jasperfx#1300): its type by name, the values the example gives
/// it, the stream it is on when the model says, and its consistency tags. Mirrors Bobcat's <c>GivenEvent</c>.
/// </summary>
/// <param name="Event">The event type's name, as the board or the spec names it.</param>
public sealed record GivenEventDescriptor(string Event)
{
    private IReadOnlyDictionary<string, string> _values = SpecificationBody.NoValues;
    private IReadOnlyDictionary<string, string> _tags = SpecificationBody.NoValues;

    /// <summary>Field name → value, as text. Never null.</summary>
    public IReadOnlyDictionary<string, string> Values
    {
        get => _values;
        init => _values = value ?? SpecificationBody.NoValues;
    }

    /// <summary>The aggregate whose stream the event is on, when the model declares it; null leaves it to the slice's.</summary>
    public string? Stream { get; init; }

    /// <summary>Tag name → value, for the fields the model marks as consistency tags; empty for an untagged event. Never null.</summary>
    public IReadOnlyDictionary<string, string> Tags
    {
        get => _tags;
        init => _tags = value ?? SpecificationBody.NoValues;
    }

    /// <summary>Display form: the event, its values, and the stream when there is one.</summary>
    public override string ToString()
        => $"{Event}{SpecificationText.Values(Values)}{(Stream is null ? "" : $" on {Stream}")}";
}

/// <summary>
/// A read model the act decides against (jasperfx#1300), stored as it is: one document's values, or the rows
/// of a list. Mirrors Bobcat's <c>ContextReadModel</c>.
/// </summary>
/// <param name="ReadModel">The read model type's name.</param>
public sealed record ContextReadModelDescriptor(string ReadModel)
{
    private IReadOnlyDictionary<string, string> _values = SpecificationBody.NoValues;

    /// <summary>The one document's values, as text. Never null.</summary>
    public IReadOnlyDictionary<string, string> Values
    {
        get => _values;
        init => _values = value ?? SpecificationBody.NoValues;
    }

    /// <summary>The rows, for a list read model; null for a single document.</summary>
    public IReadOnlyList<IReadOnlyDictionary<string, string>>? Rows { get; init; }

    /// <summary>Display form: the read model and its values, or its row count.</summary>
    public override string ToString()
        => Rows is null ? $"{ReadModel}{SpecificationText.Values(Values)}" : $"{ReadModel} ({Rows.Count} rows)";
}

/// <summary>The one display rule for example values: <c>{ CourseId: c-1, StudentId: s-1 }</c>, or nothing when there are none.</summary>
internal static class SpecificationText
{
    public static string Values(IReadOnlyDictionary<string, string> values)
        => values.Count == 0 ? "" : " { " + string.Join(", ", values.Select(x => $"{x.Key}: {x.Value}")) + " }";
}
