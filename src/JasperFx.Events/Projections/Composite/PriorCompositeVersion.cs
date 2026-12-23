using JasperFx.Core;
using JasperFx.Core.Reflection;
using JasperFx.Events.Aggregation;

namespace JasperFx.Events.Projections.Composite;

/// <summary>
/// marten#6420: how the members of the prior version of a composite projection differ from the members it has now. A
/// member that is not mentioned here runs the same code in both versions.
/// </summary>
public class PriorCompositeVersion<TOperations, TQuerySession> where TOperations : TQuerySession, IStorageOperations
{
    private readonly List<Replacement> _replacements = [];
    private readonly List<MemberReference> _left = [];
    private readonly List<(int Stage, IProjectionSource<TOperations, TQuerySession> Projection)> _added = [];
    private readonly HashSet<string> _abandoned = new(StringComparer.OrdinalIgnoreCase);

    private sealed record MemberReference(string Description, Func<IProjectionSource<TOperations, TQuerySession>, bool> Matches);

    private sealed record Replacement(MemberReference Member, IProjectionSource<TOperations, TQuerySession> Prior);

    /// <summary>
    /// Members of the prior version that it stops running, because the current code has no projection for them any more
    /// </summary>
    internal IReadOnlySet<string> Abandoned => _abandoned;

    /// <summary>
    /// The prior version runs <typeparamref name="TOld" /> where the new version runs <typeparamref name="TNew" />,
    /// because the new projection can't write the documents of the prior version.
    /// </summary>
    /// <typeparam name="TNew">The projection of the member, or the document type of a member that is a snapshot</typeparam>
    /// <typeparam name="TOld">The projection as it was in the prior version</typeparam>
    public void Replace<TNew, TOld>() where TOld : IProjectionSource<TOperations, TQuerySession>, new()
        => Replace<TNew>(new TOld());

    /// <summary>
    /// The prior version runs <paramref name="prior" /> where the new version runs <typeparamref name="TNew" />
    /// </summary>
    /// <typeparam name="TNew">The projection of the member, or the document type of a member that is a snapshot</typeparam>
    /// <param name="prior">The projection as it was in the prior version</param>
    public void Replace<TNew>(IProjectionSource<TOperations, TQuerySession> prior)
        => replace(referenceTo(typeof(TNew)), prior);

    /// <summary>
    /// The prior version runs <paramref name="prior" /> where the new version runs the member with this name. For a
    /// composite with more than one member of the same type.
    /// </summary>
    public void Replace(string memberName, IProjectionSource<TOperations, TQuerySession> prior)
        => replace(referenceTo(memberName), prior);

    /// <summary>
    /// The prior version does not have this member: it is new in the version the code is moving to.
    /// </summary>
    /// <typeparam name="T">The projection of the member, or the document type of a member that is a snapshot</typeparam>
    public void Without<T>() => _left.Add(referenceTo(typeof(T)));

    /// <summary>
    /// The prior version does not have the member with this name. For a member of the new version, that says it is new.
    /// For any other name it says that the prior version had a member that the new version does not have, and that it
    /// does not have to be kept up to date any more. Use <see cref="Add" /> to keep it up to date.
    /// </summary>
    public void Without(string memberName) => _abandoned.Add(memberName);

    /// <summary>
    /// The prior version has a member that the new version does not have
    /// </summary>
    /// <param name="projection">The projection as it was in the prior version</param>
    /// <param name="stageNumber">The stage it ran in</param>
    public void Add(IProjectionSource<TOperations, TQuerySession> projection, int stageNumber = 1)
    {
        prepare(projection);
        _added.Add((stageNumber, projection));
    }

    /// <inheritdoc cref="Add(IProjectionSource{TOperations,TQuerySession},int)" />
    public void Add<T>(int stageNumber = 1) where T : IProjectionSource<TOperations, TQuerySession>, new()
        => Add(new T(), stageNumber);

    private void replace(MemberReference member, IProjectionSource<TOperations, TQuerySession> prior)
    {
        prepare(prior);
        _replacements.Add(new Replacement(member, prior));
    }

    private static void prepare(IProjectionSource<TOperations, TQuerySession> projection)
    {
        if (projection is not ProjectionBase source) return;

        source.AssembleAndAssertValidity();
        source.Lifecycle = ProjectionLifecycle.Async;
    }

    private static bool hasDefaultName(ProjectionBase projection) =>
        projection.Name == projection.GetType().Name ||
        projection is IAggregateProjection { AggregateType: var type } && projection.Name == type.Name ||
        projection is IAggregateProjection aggregate && projection.Name == aggregate.AggregateType.NameInCode();

    private static MemberReference referenceTo(string name) => new($"'{name}'", x => x.Name.EqualsIgnoreCase(name));

    private static MemberReference referenceTo(Type type) => new(type.FullNameInCode(), x =>
        x.GetType() == type || projectionTypeOf(x) == type || (x as IAggregateProjection)?.AggregateType == type);

    // A member that is resolved from a container knows its type before it can be resolved
    private static Type projectionTypeOf(IProjectionSource<TOperations, TQuerySession> member) =>
        member is ICompositeMember declared ? declared.ProjectionType : member.ImplementationType;

    /// <summary>
    /// Every projection that is mentioned here
    /// </summary>
    internal IEnumerable<IProjectionSource<TOperations, TQuerySession>> Projections =>
        _replacements.Select(x => x.Prior).Concat(_added.Select(x => x.Projection));

    /// <summary>
    /// From the members of a version to the members of the version before it
    /// </summary>
    /// <param name="members"></param>
    /// <param name="problems">What is wrong with this configuration</param>
    internal void ApplyTo(List<PriorCompositeMember<TOperations, TQuerySession>> members, List<string> problems)
    {
        var before = members.ToArray();
        var removed = new HashSet<PriorCompositeMember<TOperations, TQuerySession>>(ReferenceEqualityComparer.Instance);
        var replaced = new HashSet<PriorCompositeMember<TOperations, TQuerySession>>(ReferenceEqualityComparer.Instance);

        foreach (var member in _left.Select(x => find(x, "Without"))) if (member != null) removed.Add(member);
        foreach (var member in before.Where(x => _abandoned.Contains(x.Projection.Name))) removed.Add(member);

        foreach (var replacement in _replacements)
        {
            if (find(replacement.Member, "Replace") is not { } member) continue;

            if (removed.Contains(member) || !replaced.Add(member))
            {
                problems.Add($"the prior version is told more than once what to do with member '{member.Projection.Name}'");
                continue;
            }

            // The progression of the prior version is under the name the member had, which is the name it still has
            // unless the old projection says otherwise
            if (replacement.Prior is ProjectionBase prior && hasDefaultName(prior)) prior.Name = member.Projection.Name;
            members[members.IndexOf(member)] = member with { Projection = replacement.Prior };
        }

        members.RemoveAll(removed.Contains);
        foreach (var (stage, projection) in _added) members.Add(new(stage, null, projection));

        PriorCompositeMember<TOperations, TQuerySession>? find(MemberReference reference, string method)
        {
            var found = before.Where(x => reference.Matches(x.Projection)).ToArray();
            if (found.Length == 1) return found[0];

            problems.Add(found.Length == 0
                ? $"{method}() names {reference.Description}, which is not a member of the version the code is moving to. The members are {before.Select(x => $"'{x.Projection.Name}'").Join(", ")}"
                : $"{method}() names {reference.Description}, and more than one member is that: {found.Select(x => $"'{x.Projection.Name}'").Join(", ")}. Use the name of the member instead");
            return null;
        }
    }
}

/// <summary>
/// A member of a prior version of a composite, and the member of the current version that it was or that replaced it
/// </summary>
internal sealed record PriorCompositeMember<TOperations, TQuerySession>(
    int Stage,
    IProjectionSource<TOperations, TQuerySession>? Current,
    IProjectionSource<TOperations, TQuerySession> Projection) where TOperations : TQuerySession, IStorageOperations;

/// <summary>
/// marten#6420: a member of a composite projection that stands in for the projection it runs, like one that is resolved
/// from a container.
/// </summary>
public interface ICompositeMember
{
    /// <summary>
    /// The projection this member runs. Has to be known before the member can be used.
    /// </summary>
    Type ProjectionType { get; }
}
