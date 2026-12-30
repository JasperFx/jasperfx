using System.Collections.Concurrent;
using System.Globalization;
using System.Reflection;
using JasperFx.Events.Descriptors;
using JasperFx.Events.Subscriptions;

namespace JasperFx.Events.Projections.Definitions;

// Building the definition of a registered projection (jasperfx#1575, marten#6006). Nothing here touches a
// database, and nothing is computed until it is asked for.
public sealed partial class ProjectionDefinition
{
    // Mirrors ProjectionCodeHashAnalyzer.FrameworkAssemblyNames in the source generator
    private static readonly HashSet<string> _frameworkAssemblyNames = new(StringComparer.Ordinal)
    {
        "JasperFx.Events",
        "Marten",
        "Marten.EntityFrameworkCore",
        "Polecat",
        "Polecat.EntityFrameworkCore",
        "Fisher",
        "Fisher.EntityFrameworkCore"
    };

    private static readonly ConcurrentDictionary<Assembly, bool> _frameworkAssemblies = new();

    /// <summary>
    /// Does this assembly hold a framework's projection base classes: JasperFx.Events, an event store, or an
    /// assembly marked with <see cref="ProjectionFrameworkAssemblyAttribute" />? Their code is not part of an
    /// application's projection definitions.
    /// </summary>
    public static bool IsFrameworkAssembly(Assembly assembly)
    {
        return _frameworkAssemblies.GetOrAdd(assembly, static a =>
            a == typeof(ProjectionDefinition).Assembly
            || (a.GetName().Name is { } name && _frameworkAssemblyNames.Contains(name))
            || a.IsDefined(typeof(ProjectionFrameworkAssemblyAttribute), false));
    }

    /// <summary>
    /// Does a projection of this kind and lifecycle have a definition? A subscription writes no documents, and
    /// a live aggregation stores none, so neither can go stale.
    /// </summary>
    public static bool HasDefinition(ISubscriptionSource source)
    {
        return source.Type != SubscriptionType.Subscription && source.Lifecycle != ProjectionLifecycle.Live;
    }

    /// <summary>
    /// The definition of one registered projection as this build of the application has it. Call it after the
    /// projection was validated, which a store does when it is built.
    /// </summary>
    public static ProjectionDefinition For(ISubscriptionSource source)
    {
        ArgumentNullException.ThrowIfNull(source);

        var builder = new ProjectionDefinitionBuilder(source.Name, source.Version);
        builder.Set(DefinitionKeys.Kind, source.Type.ToString());
        builder.Set(DefinitionKeys.Lifecycle, source.Lifecycle.ToString());

        if (source is EventFilterable filterable)
        {
            if (filterable.StreamType != null)
            {
                builder.Set(DefinitionKeys.StreamTypeFilter, DefinitionTypeNames.For(filterable.StreamType));
            }

            if (filterable.IncludeArchivedEvents) builder.Set(DefinitionKeys.IncludeArchived, "true");
        }

        if (source is IHasIdentityAccess identified)
        {
            builder.Set(DefinitionKeys.IdentityAccess, identified.IdentityAccess.Class.ToString());
        }

        // marten#6005: left out for one shard, so the definition of a projection that isn't split stays what it was
        if (source.Lifecycle == ProjectionLifecycle.Async && source.ShardNames() is { Length: > 1 } shards &&
            ShardLayout.ShardCountOf(shards[0]) is { } shardCount)
        {
            builder.Set(DefinitionKeys.ShardCount, shardCount.ToString(CultureInfo.InvariantCulture));
        }

        if (source is ProjectionBase projection)
        {
            // Only when they are there, so nothing changes for the projections that don't make a statement
            if (projection.Options.SaysWhatItReads)
            {
                builder.Set(DefinitionKeys.ReadsDocumentsOf, projection.Options.DocumentsRead.Count == 0
                    ? "none"
                    : string.Join(",", projection.Options.DocumentsRead.Select(DefinitionTypeNames.For)
                        .OrderBy(x => x, StringComparer.Ordinal)));
            }

            if (projection.Options.UpstreamStateIsEnough) builder.Set(DefinitionKeys.UpstreamStateIsEnough, "true");

            // marten#5247: the version above is the composite's, and what the member says itself would be lost
            if (projection.OwnVersion is { } own)
            {
                builder.Set(DefinitionKeys.MemberVersion, own.ToString(CultureInfo.InvariantCulture));
            }
        }

        // A projection registered through a wrapper (an explicit IProjection in ProjectionWrapper) describes
        // itself when it can. The name, version, lifecycle and filters above stay the wrapper's, which is what
        // was registered.
        var described = source as IProjectionDefinitionSource
                        ?? (source as IProjectionWrapper)?.InnerProjection as IProjectionDefinitionSource;

        if (described != null)
        {
            described.DescribeDefinition(builder);
        }
        else
        {
            // An explicit IProjection, or a store's own projection type that does not describe itself yet
            if (source is EventFilterable { IncludedEventTypes.Count: > 0 } events)
            {
                foreach (var eventType in events.IncludedEventTypes.Distinct()) builder.Handler(eventType, "handled");
            }

            builder.CodeNotVisible(
                $"{DefinitionTypeNames.For(source.ImplementationType)} is not an aggregation or event projection the source generator hashes");
        }

        return builder.Build();
    }

    /// <summary>
    /// The definitions of several registered projections, by name. Subscriptions and live aggregations are left
    /// out (<see cref="HasDefinition" />).
    /// </summary>
    public static IReadOnlyList<ProjectionDefinition> ForAll(IEnumerable<ISubscriptionSource> sources)
    {
        var seen = new HashSet<(string, uint)>();
        var definitions = new List<ProjectionDefinition>();

        foreach (var source in sources)
        {
            if (!HasDefinition(source) || !seen.Add((source.Name, source.Version))) continue;
            definitions.Add(For(source));
        }

        definitions.Sort(static (x, y) =>
        {
            var byName = string.CompareOrdinal(x.Name, y.Name);
            return byName != 0 ? byName : x.Version.CompareTo(y.Version);
        });

        return definitions;
    }
}
