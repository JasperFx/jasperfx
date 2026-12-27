using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using JasperFx.Core.Reflection;
using JasperFx.Events.Aggregation;
using JasperFx.Events.Projections.Composite;

namespace JasperFx.Events.Projections;

// jasperfx#1533: projection registrations every store refuses or warns about when it is built. Marten, Polecat and
// Fisher each carried a copy of these over types that already lived here, and the copies had started to drift.
public abstract partial class ProjectionGraph<TProjection, TOperations, TQuerySession>
{
    /// <summary>
    /// Refuse a natural key whose type is the store's own stream identity type: a <c>Guid</c> key on a Guid-identity
    /// store, or a bare <c>string</c> key on a string-identity store. The fetches by that type are fetches by stream
    /// identity there, so a fetch by the key would silently find nothing, or start a new stream named after the key.
    /// A bare <c>string</c> key on a Guid-identity store is a natural key, and is unaffected. Mapped natural keys are
    /// checked too.
    /// </summary>
    /// <param name="streamIdentity">The store's stream identity.</param>
    /// <exception cref="InvalidProjectionException">Naming every such key.</exception>
    public void AssertNaturalKeysAreNotStreamIdentities(StreamIdentity streamIdentity)
    {
        var messages = NaturalKeysOfTheStreamIdentityType(streamIdentity);
        if (messages.Count > 0)
        {
            throw new InvalidProjectionException(messages.ToArray());
        }
    }

    /// <summary>
    /// The messages <see cref="AssertNaturalKeysAreNotStreamIdentities" /> would refuse with, one per natural key or
    /// mapped natural key of the stream identity's type. Empty when there are none.
    /// </summary>
    public IReadOnlyList<string> NaturalKeysOfTheStreamIdentityType(StreamIdentity streamIdentity)
    {
        var streamIdentityType = streamIdentity == StreamIdentity.AsGuid ? typeof(Guid) : typeof(string);

        return AllAggregateProjections()
            .SelectMany(aggregate => new[] { aggregate.NaturalKeyDefinition }
                .Concat(aggregate.MappedNaturalKeyDefinitions)
                .OfType<NaturalKeyDefinition>()
                .Where(x => x.OuterType == streamIdentityType)
                .Select(x =>
                    $"Natural key {aggregate.AggregateType.FullNameInCode()}.{x.Member.Name} has type {streamIdentityType.FullNameInCode()}, the same type as this store's stream identity ({streamIdentity}), so fetching by it would fetch by stream identity instead. Wrap it in a strong-typed identifier, such as a record struct with a single Value property."))
            .ToList();
    }

    /// <summary>
    /// Refuse a new <c>Version</c> of an async aggregate projection that calls
    /// <see cref="AsyncOptions.SubscribeFromPriorVersionMark" /> in a store that runs no projection backfills
    /// (marten#6186). The new version writes its documents to a new, empty table, and starting where the prior version
    /// left off means the events before that mark are never applied, so every document would be built without its
    /// history. Event projections, <c>Version</c> 1 (no prior version, so the mark is the projection's own progress)
    /// and inline projections (the daemon never starts one) are left alone, and so is an inline composite.
    /// </summary>
    /// <param name="storeName">The store's product name, for the message, such as <c>Marten</c>.</param>
    /// <param name="backfillIssueUrl">The store's issue for projection backfills, for the message.</param>
    /// <param name="compositeMembersKeepTheirOwnVersions">
    /// True when a composite's member runs, and writes, under its own <c>Version</c> (Polecat's and Fisher's
    /// <c>KeepUnchangedMembers</c>): only members above version 1 can then be new, empty tables, so only those are
    /// named, and a composite whose members are all at version 1 is accepted. False names every aggregate member of a
    /// version-bumped composite, for a store whose members always move with the composite (Marten until marten#5247).
    /// </param>
    /// <exception cref="InvalidProjectionException">Naming every such projection.</exception>
    public void AssertNoPriorVersionMarkOnVersionedAggregates(string storeName, string backfillIssueUrl,
        bool compositeMembersKeepTheirOwnVersions)
    {
        var messages = PriorVersionMarksOnVersionedAggregates(storeName, backfillIssueUrl,
            compositeMembersKeepTheirOwnVersions);
        if (messages.Count > 0)
        {
            throw new InvalidProjectionException(messages.ToArray());
        }
    }

    /// <summary>
    /// The messages <see cref="AssertNoPriorVersionMarkOnVersionedAggregates" /> would refuse with. Empty when there
    /// are none.
    /// </summary>
    public IReadOnlyList<string> PriorVersionMarksOnVersionedAggregates(string storeName, string backfillIssueUrl,
        bool compositeMembersKeepTheirOwnVersions)
    {
        var messages = new List<string>();
        var all = All;

        foreach (var aggregate in all.OfType<IAggregateProjection>())
        {
            if (aggregate.Lifecycle != ProjectionLifecycle.Async || aggregate.Version <= 1) continue;
            if (!aggregate.Options.StartsFromPriorVersionMark) continue;

            messages.Add(priorVersionMarkMessage(
                $"Aggregate projection for {aggregate.AggregateType.FullNameInCode()}", aggregate.Version, storeName,
                backfillIssueUrl));
        }

        foreach (var composite in all.OfType<CompositeProjection<TOperations, TQuerySession>>())
        {
            if (composite.Lifecycle != ProjectionLifecycle.Async || composite.Version <= 1) continue;
            if (!composite.Options.StartsFromPriorVersionMark) continue;

            var aggregates = membersOf(composite)
                .OfType<IAggregateProjection>()
                .Where(x => !compositeMembersKeepTheirOwnVersions || x.Version > 1)
                .Select(x => x.AggregateType.FullNameInCode())
                .Distinct()
                .ToArray();
            if (aggregates.Length == 0) continue;

            messages.Add(priorVersionMarkMessage(
                $"Composite projection '{composite.Name}', which projects {string.Join(", ", aggregates)},",
                composite.Version, storeName, backfillIssueUrl));
        }

        return messages;
    }

    private static string priorVersionMarkMessage(string subject, uint version, string storeName,
        string backfillIssueUrl) =>
        $"{subject} is at Version {version} and calls Options.SubscribeFromPriorVersionMark(). A new version of an aggregate projection writes its documents to a new, empty table, and {storeName} does not run projection backfills ({backfillIssueUrl}), so the events before the prior version's mark would never be applied and every document would be built without its history. Remove SubscribeFromPriorVersionMark() to let the new version catch up over the whole event history, or rebuild it.";

    /// <summary>
    /// The names of the registered Inline projections that override <c>RaiseSideEffects()</c> in the application's own
    /// code: an override declared in JasperFx.Events or in <paramref name="storeAssembly" /> does not count. A store
    /// warns about each one when its side effects run on inline projections (marten#6144), since an upgraded
    /// application may start publishing messages on commit without having changed a line. The warning's text, which
    /// names the store's versions, and the check of the store's own switch stay with the store.
    /// </summary>
    /// <param name="storeAssembly">The store's own assembly, whose projection base classes are not the application's.</param>
    public IReadOnlyList<string> InlineProjectionsThatRaiseSideEffects(Assembly storeAssembly)
    {
        ArgumentNullException.ThrowIfNull(storeAssembly);

        return All
            .OfType<ProjectionBase>()
            .Where(x => x.Lifecycle == ProjectionLifecycle.Inline && overridesRaiseSideEffects(x.GetType(), storeAssembly))
            .Select(x => x.Name)
            .ToList();
    }

    [UnconditionalSuppressMessage("Trimming", "IL2070",
        Justification = "Projection types are registered by the application and preserved per the AOT publishing guide. A trimmed RaiseSideEffects override only means the startup warning is not written.")]
    private static bool overridesRaiseSideEffects(Type projectionType, Assembly storeAssembly)
    {
        try
        {
            return projectionType
                .GetMethods(BindingFlags.Public | BindingFlags.Instance)
                .Any(m => m.Name == "RaiseSideEffects"
                          && m.DeclaringType != m.GetBaseDefinition().DeclaringType
                          && m.DeclaringType!.Assembly != typeof(ProjectionBase).Assembly
                          && m.DeclaringType.Assembly != storeAssembly);
        }
        catch (Exception)
        {
            // Only feeds a warning, so a reflection failure must never stop the store from building
            return false;
        }
    }
}
