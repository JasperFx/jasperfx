namespace JasperFx.Events.Projections;

/// <summary>
///     A projection that groups events by their stored DCB tags (<c>IdentityFromTag&lt;TTag&gt;()</c>), so that
///     <see cref="ProjectionGraph{TProjection,TOperations,TQuerySession}.AssertValidity{T}" /> can refuse one whose tag
///     type the store never registered (marten#6226).
/// </summary>
internal interface ITagGroupedProjection
{
    /// <summary>The tag types of the projection's <c>IdentityFromTag</c> rules. Empty when it has none.</summary>
    IReadOnlyList<Type> IdentityTagTypes { get; }
}
