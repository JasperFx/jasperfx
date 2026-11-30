using System.Text.Json.Serialization;
using JasperFx.Descriptors;

namespace JasperFx.Events.EventModeling;

/// <summary>
/// A specification bound to a slice — the typed <c>Specification</c> slot of
/// jasperfx#687. Stamped by the source that owns the binding (the Bobcat
/// generator, a code-first spec runner), <em>never hand-typed</em>: the identity
/// plus the CLR types the spec's steps resolved is what lets drift colouring read
/// real evidence (no spec → orange, passing → green, failing → red, a spec
/// touching undeclared types → yellow).
/// </summary>
/// <param name="Identity">
///     Stable spec identity in the form <c>{Feature}/{Scenario}</c> — the same key Bobcat
///     publishes on <c>scenario_finished</c>, so run evidence joins on it.
/// </param>
/// <param name="ResolvedTypes">
///     CLR types the specification's steps resolved against the compilation (commands sent,
///     events expected, read models asserted on), in step order, deduplicated. Empty when the
///     binding source cannot resolve types (e.g. a spec bound by identity only).
/// </param>
[method: JsonConstructor]
public sealed record SpecificationDescriptor(
    string Identity,
    IReadOnlyList<TypeDescriptor> ResolvedTypes)
{
    private readonly SpecificationBody? _body;
    private readonly string? _rule;

    /// <summary>Bind by identity only, with no resolved types.</summary>
    public SpecificationDescriptor(string identity) : this(identity, Array.Empty<TypeDescriptor>())
    {
    }

    /// <summary>
    /// CLR types the specification's steps resolved against the compilation, in step order. Never
    /// null: a JSON payload that omits the member leaves the constructor parameter at its
    /// <c>default</c>, which for a non-nullable list is null (jasperfx#807).
    /// </summary>
    public IReadOnlyList<TypeDescriptor> ResolvedTypes { get; init; } = ResolvedTypes ?? Array.Empty<TypeDescriptor>();

    /// <summary>
    /// The example as the specification states it — givens, the act and the outcomes — when the source
    /// carries one (jasperfx#1300). Null when the binding source knows only the identity. A console draws a
    /// declared slice's examples from it before any spec file exists; an import puts it on the
    /// <see cref="EventModelProvenance.Declared"/> rung, a spec manifest on <see cref="EventModelProvenance.Specified"/>,
    /// and a merge lets the higher rung's body replace the lower's without ever raising a disagreement.
    /// </summary>
    /// <remarks>
    /// When the specification also states a <see cref="Rule"/>, this reads back with its
    /// <see cref="SpecificationBody.Rule"/> set to that rule, so the two cannot be seen to disagree (jasperfx#1307).
    /// </remarks>
    public SpecificationBody? Body
    {
        get => _body is { } body && _rule is { } rule && !string.Equals(body.Rule, rule, StringComparison.Ordinal)
            ? body with { Rule = rule }
            : _body;
        init => _body = value;
    }

    /// <summary>
    /// The rule this specification claims, stated on the binding itself rather than in a <see cref="Body"/>
    /// (jasperfx#1307) — what Bobcat's <c>[BobcatSpec(typeof(X), Rule = "…")]</c> says, whether or not the
    /// specification carries an example. Null when the binding names none. Trimmed; white space alone reads as null.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A claim, matched by text against the slice's <see cref="EventModelSliceDescriptor.Rules"/>. Read
    /// <see cref="ClaimedRule"/> for the rule a specification claims by either route.
    /// </para>
    /// <para>
    /// <b>This wins over <see cref="SpecificationBody.Rule"/> when both are present.</b> The binding is what the
    /// specification's author wrote on the specification; a body's rule is part of an example, which may have been
    /// carried over from a board on a lower rung. <see cref="Body"/> is read back in agreement with it.
    /// </para>
    /// </remarks>
    public string? Rule
    {
        get => _rule;
        init => _rule = RuleDescriptor.Normalize(value);
    }

    /// <summary>
    /// The rule the specification claims, by either route: <see cref="Rule"/>, else the
    /// <see cref="SpecificationBody.Rule"/> of its <see cref="Body"/>, trimmed (jasperfx#1307). Null when it claims
    /// none. What <see cref="EventModelSliceDescriptor.ExampleMap"/> groups by.
    /// </summary>
    [JsonIgnore]
    public string? ClaimedRule => _rule ?? RuleDescriptor.Normalize(_body?.Rule);

    /// <summary>The <c>{Feature}</c> half of <see cref="Identity"/>, or the whole identity when it has no separator.</summary>
    [JsonIgnore]
    public string Feature
    {
        get
        {
            var index = Identity.IndexOf('/');
            return index < 0 ? Identity : Identity[..index];
        }
    }

    /// <summary>The <c>{Scenario}</c> half of <see cref="Identity"/>, or null when it has no separator.</summary>
    [JsonIgnore]
    public string? Scenario
    {
        get
        {
            var index = Identity.IndexOf('/');
            return index < 0 ? null : Identity[(index + 1)..];
        }
    }
}
