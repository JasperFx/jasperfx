using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;

namespace JasperFx.Events.Aggregation;

public interface IAggregateProjection
{
    Type IdentityType { get; }
    Type AggregateType { get; }

    ProjectionLifecycle Lifecycle { get; }

    AggregationScope Scope { get; }

    uint Version { get; }

    /// <summary>
    /// The prior version that keeps running, and keeps being served, next to <see cref="Version" />. Null when only
    /// <see cref="Version" /> runs.
    /// </summary>
    /// <remarks>
    /// Defaults to none, so an implementation compiled against an older JasperFx keeps loading.
    /// </remarks>
    uint? PriorVersion => null;

    Type[] AllEventTypes { get; }

    AsyncOptions Options { get; }

    /// <summary>
    /// The natural key definition for this aggregate, if one is configured via [NaturalKey] attribute.
    /// </summary>
    NaturalKeyDefinition? NaturalKeyDefinition { get; }

    /// <summary>
    /// Natural keys on this aggregate whose lookup is owned by another projection, configured via
    /// <c>[NaturalKey(SourceProjection = ...)]</c> or <c>[MappedNaturalKey&lt;T&gt;]</c>. Each has a distinct
    /// key type, also distinct from <see cref="NaturalKeyDefinition" />'s.
    /// </summary>
    /// <remarks>
    /// Defaults to none, so an implementation compiled against an older JasperFx keeps loading (jasperfx#933).
    /// </remarks>
    NaturalKeyDefinition[] MappedNaturalKeyDefinitions => [];
}