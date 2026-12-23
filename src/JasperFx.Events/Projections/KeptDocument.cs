namespace JasperFx.Events.Projections;

/// <summary>
/// marten#6420: a document type that is published by a projection that keeps its prior version. At least one of
/// <see cref="Current" /> and <see cref="Prior" /> is there.
/// </summary>
/// <param name="DocumentType"></param>
/// <param name="Registration">
/// The projection with <c>KeepPriorVersion()</c>. For a member of a composite, that is the composite
/// </param>
/// <param name="PriorVersion">The version that readers are served from</param>
/// <param name="Current">
/// Builds the documents in the version the code is moving to. Null for a document that this version does not have any more
/// </param>
/// <param name="Prior">
/// Builds the documents in the prior version. Null for a document that is new. The same object as
/// <see cref="Current" /> when both versions share the projection.
/// </param>
public sealed record KeptDocument<TOperations, TQuerySession>(
    Type DocumentType,
    IProjectionSource<TOperations, TQuerySession> Registration,
    uint PriorVersion,
    IProjectionSource<TOperations, TQuerySession>? Current,
    IProjectionSource<TOperations, TQuerySession>? Prior)
    where TOperations : TQuerySession, IStorageOperations
{
    /// <summary>
    /// The version the code is moving to
    /// </summary>
    public uint Version => Registration.Version;

    /// <summary>
    /// For a document that is in one version only because <c>Replace()</c> put another projection in its place: the
    /// projection that has that place in the other version.
    /// </summary>
    public IProjectionSource<TOperations, TQuerySession>? Replacement { get; init; }
}
