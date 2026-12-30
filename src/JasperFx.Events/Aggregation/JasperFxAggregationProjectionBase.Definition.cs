using JasperFx.Events.Projections.Definitions;

namespace JasperFx.Events.Aggregation;

public abstract partial class JasperFxAggregationProjectionBase<TDoc, TId, TOperations, TQuerySession>
    : IProjectionDefinitionSource
{
    /// <summary>
    /// jasperfx#1575: the document and its members, the identity, the handled event types with their kinds of
    /// handler, the identity rules, and the code hashes of the projection class and of the aggregate. Read from
    /// types and signatures. Nothing here reads a method body.
    /// </summary>
    void IProjectionDefinitionSource.DescribeDefinition(ProjectionDefinitionBuilder builder)
    {
        builder.Document(typeof(TDoc));
        builder.Identity(typeof(TId));

        var eventTypes = AllEventTypes;
        if (eventTypes.Length == 0)
        {
            builder.HandlesEveryEvent();
        }
        else
        {
            foreach (var deleted in DeleteEvents) builder.Handler(deleted, "DeleteEvent");
            foreach (var transformed in TransformedEvents) builder.Handler(transformed, "Transform");

            builder.HandlersFromSignatures(eventTypes, typeof(TDoc), [typeof(TDoc), GetType()]);
        }

        describeIdentityRules(builder);

        // Only when they are there, so nothing changes for the projections that don't make a statement
        if (Options.SaysWhatItReads)
        {
            builder.Set(DefinitionKeys.ReadsDocumentsOf, Options.DocumentsRead.Count == 0
                ? "none"
                : string.Join(",", Options.DocumentsRead.Select(DefinitionTypeNames.For)
                    .OrderBy(x => x, StringComparer.Ordinal)));
        }

        if (Options.UpstreamStateIsEnough) builder.Set(DefinitionKeys.UpstreamStateIsEnough, "true");

        builder.CodeOfProjection(GetType());
        builder.CodeOfAggregate(typeof(TDoc));
    }

    /// <summary>
    /// The identity rules of a multi-stream projection. A single-stream projection has none: an identity's
    /// events are its stream.
    /// </summary>
    internal virtual void describeIdentityRules(ProjectionDefinitionBuilder builder)
    {
    }
}
