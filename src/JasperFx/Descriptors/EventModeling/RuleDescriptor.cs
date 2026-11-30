namespace JasperFx.Events.EventModeling;

/// <summary>
/// One rule of a slice — Example Mapping's middle layer, the business rule the slice's examples illustrate:
/// "Cannot withdraw more than the balance" (jasperfx#1307). See <see cref="EventModelSliceDescriptor.Rules"/>.
/// </summary>
/// <remarks>
/// <para>
/// <b>Declared on the model, claimed by specifications.</b> A rule is stated once, on the slice, with
/// <c>Rule("…")</c> or by a board import. A specification claims one through
/// <see cref="SpecificationDescriptor.Rule"/>. The two meet <em>by text</em>, compared ordinally after trimming
/// (<see cref="SameText"/>), which is what lets a misspelt claim show up as a rule the slice does not declare.
/// </para>
/// <para>
/// <b>A record, not a string</b>, where <see cref="EventModelSliceDescriptor.RejectionReasons"/> is a list of
/// strings: a rule is something examples hang from, so it has room to carry more than its text without a wire
/// change. Today that is the rung that stated it.
/// </para>
/// </remarks>
/// <param name="Text">The rule, in the words of the conversation. Also its key: rules merge by text.</param>
public sealed record RuleDescriptor(string Text)
{
    /// <summary>
    /// Which rung of the provenance ladder stated this rule. Null on a slice straight from one source, where it
    /// reads as that slice's own <see cref="EventModelSliceDescriptor.Provenance"/>; stamped on every rule by
    /// <see cref="EventModelSliceDescriptor.Merge"/>. Read it through
    /// <see cref="EventModelSliceDescriptor.ProvenanceOf"/>.
    /// </summary>
    /// <remarks>
    /// Carried on the rule rather than as an <see cref="EventModelRole"/> in
    /// <see cref="EventModelSliceDescriptor.ClaimedBy"/>. A role lands on the wire as a dictionary key, and
    /// System.Text.Json refuses a key it has no enum member for, so a new role makes every merged slice that uses
    /// it unreadable to a consumer built before it. A member an older consumer does not know is skipped.
    /// </remarks>
    public EventModelProvenance? Provenance { get; init; }

    /// <summary>A rule's text as it is compared: trimmed, or null when there is nothing but white space.</summary>
    public static string? Normalize(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();

    /// <summary>
    /// Whether two texts name the same rule: equal ordinally once trimmed. Case and inner spacing count, on
    /// purpose — a claim that differs from the declared rule by a letter is the typo the join exists to catch.
    /// </summary>
    public static bool SameText(string? first, string? second)
    {
        var a = Normalize(first);
        return a is not null && string.Equals(a, Normalize(second), StringComparison.Ordinal);
    }

    /// <summary>The rule's text.</summary>
    public override string ToString() => Text;
}

/// <summary>
/// One rule of a slice's <see cref="ExampleMapDescriptor"/> with the specifications that claim it
/// (jasperfx#1307).
/// </summary>
/// <param name="Text">The rule.</param>
/// <param name="Specifications">
///     The <c>{Feature}/{Scenario}</c> identities of the specifications claiming the rule, in binding order.
///     Identities rather than the descriptors, so the map stays small on the wire; join them back to
///     <see cref="EventModelSliceDescriptor.Specifications"/> for a body, and to run evidence for a verdict.
/// </param>
public sealed record ExampleMapRule(string Text, IReadOnlyList<string> Specifications)
{
    /// <summary>The identities of the specifications claiming the rule. Never null (jasperfx#807's treatment).</summary>
    public IReadOnlyList<string> Specifications { get; init; } = Specifications ?? Array.Empty<string>();

    /// <summary>
    /// Whether the slice declares the rule (<see cref="EventModelSliceDescriptor.Rules"/> has it). False for a rule
    /// known only because a specification claims it.
    /// </summary>
    public bool Declared { get; init; }

    /// <summary>
    /// The rung the rule comes from: the rung that declared it (<see cref="EventModelSliceDescriptor.ProvenanceOf"/>),
    /// or for a rule only a specification claims the rung of the slice's <see cref="EventModelRole.Specifications"/>.
    /// </summary>
    public EventModelProvenance? Provenance { get; init; }

    /// <summary>Whether any specification claims the rule. A declared rule with none is a hotspot.</summary>
    public bool HasExamples => Specifications.Count > 0;

    /// <summary>Value equality, comparing <see cref="Specifications"/> element-wise (the jasperfx#853 lesson).</summary>
    public bool Equals(ExampleMapRule? other)
        => other is not null
           && Text == other.Text
           && Declared == other.Declared
           && Provenance == other.Provenance
           && Specifications.SequenceEqual(other.Specifications, StringComparer.Ordinal);

    /// <inheritdoc />
    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Text);
        hash.Add(Declared);
        hash.Add(Provenance);
        foreach (var identity in Specifications) hash.Add(identity, StringComparer.Ordinal);
        return hash.ToHashCode();
    }
}

/// <summary>
/// A slice read the way an Example Mapping session lays it out: its rules, the specifications grouped under the
/// rule each claims, the specifications that claim none, and its open questions (jasperfx#1307). Computed from
/// <see cref="EventModelSliceDescriptor.Rules"/>, <see cref="EventModelSliceDescriptor.Specifications"/> and
/// <see cref="EventModelSliceDescriptor.Hotspots"/> on every read, like
/// <see cref="EventModelSliceDescriptor.Elements"/>, so a deserializer ignores it and recomputes, and every canvas
/// draws the same grouping.
/// </summary>
/// <remarks>
/// <b>The grouping, not the verdict.</b> Whether a rule is done (every claiming specification passes) or in
/// progress (one fails) is run evidence, which the host holds and the descriptor does not. Join
/// <see cref="ExampleMapRule.Specifications"/> to it by identity.
/// </remarks>
/// <param name="Rules">
///     The declared rules in declaration order, then the rules only a specification claims, in first-claim order.
/// </param>
/// <param name="SpecificationsWithoutRule">The identities of the bound specifications that claim no rule, in binding order.</param>
/// <param name="Questions">The slice's open questions, as asked: the text of each <see cref="HotspotDescriptor.IsQuestion"/> hotspot.</param>
public sealed record ExampleMapDescriptor(
    IReadOnlyList<ExampleMapRule> Rules,
    IReadOnlyList<string> SpecificationsWithoutRule,
    IReadOnlyList<string> Questions)
{
    /// <summary>
    /// How many rules make a slice a candidate for splitting: this many or more (jasperfx#1307). The Example
    /// Mapping heuristic, computed — a story that needs a table full of rules is more than one story.
    /// </summary>
    public const int SplitCandidateRuleCount = 5;

    /// <summary>The rules. Never null (jasperfx#807's treatment).</summary>
    public IReadOnlyList<ExampleMapRule> Rules { get; init; } = Rules ?? Array.Empty<ExampleMapRule>();

    /// <summary>The identities of the specifications that claim no rule. Never null.</summary>
    public IReadOnlyList<string> SpecificationsWithoutRule { get; init; } = SpecificationsWithoutRule ?? Array.Empty<string>();

    /// <summary>The open questions. Never null.</summary>
    public IReadOnlyList<string> Questions { get; init; } = Questions ?? Array.Empty<string>();

    /// <summary>A map with no rules, no specifications and no questions.</summary>
    public static ExampleMapDescriptor Empty { get; } = new(Array.Empty<ExampleMapRule>(), Array.Empty<string>(), Array.Empty<string>());

    /// <summary>No rules and no questions: nothing of Example Mapping has been said about the slice.</summary>
    public bool IsEmpty => Rules.Count == 0 && Questions.Count == 0;

    /// <summary>
    /// Whether the slice has <see cref="SplitCandidateRuleCount"/> rules or more, declared or claimed. A signal to
    /// look at, never a finding: nothing is wrong with the model, so it is a flag here and not a hotspot.
    /// </summary>
    public bool IsSplitCandidate => Rules.Count >= SplitCandidateRuleCount;

    /// <summary>The rule the specification with <paramref name="specificationIdentity"/> is grouped under, or null when it claims none.</summary>
    public ExampleMapRule? RuleOf(string specificationIdentity)
        => Rules.FirstOrDefault(x => x.Specifications.Contains(specificationIdentity, StringComparer.Ordinal));

    /// <summary>Value equality, comparing the lists element-wise (the jasperfx#853 lesson).</summary>
    public bool Equals(ExampleMapDescriptor? other)
        => other is not null
           && Rules.SequenceEqual(other.Rules)
           && SpecificationsWithoutRule.SequenceEqual(other.SpecificationsWithoutRule, StringComparer.Ordinal)
           && Questions.SequenceEqual(other.Questions, StringComparer.Ordinal);

    /// <inheritdoc />
    public override int GetHashCode()
    {
        var hash = new HashCode();
        foreach (var rule in Rules) hash.Add(rule);
        foreach (var identity in SpecificationsWithoutRule) hash.Add(identity, StringComparer.Ordinal);
        foreach (var question in Questions) hash.Add(question, StringComparer.Ordinal);
        return hash.ToHashCode();
    }
}
