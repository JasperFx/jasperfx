namespace JasperFx.Events.Projections.Composite;

/// <summary>
/// marten#6544: a document of a composite's member that was created and deleted within one page, so it was never stored.
/// A later stage isn't handed it like other changes: only a document that has something to lose hears of its deletion.
/// </summary>
/// <param name="Deletion">What a later stage hears</param>
/// <param name="Identity">The identity of the document</param>
/// <param name="Position">The sequence of the event that deleted it last</param>
/// <param name="Document">The event that would have handed the document itself to a later stage</param>
internal sealed record BriefDocument(ICanWrapEvent Deletion, object Identity, long Position, Type Document);

/// <summary>The deletion of a <see cref="BriefDocument" /> on its way to the later stages.</summary>
internal sealed record BriefDeletion(IEvent Event, long Position, Type Document);
