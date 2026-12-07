using JasperFx.Descriptors;

namespace JasperFx.Events.EventModeling;

/// <summary>
/// Every <see cref="TypeDescriptor"/> an Event Model stores, rewritten through one function that also learns the
/// rung of the claim the type sits in. Computed members (elements, edges, links, the hotspots derived on read) are
/// left out: they are recomputed from these.
/// </summary>
/// <remarks>
/// What the label pass walks to give a type one label across the canvas (<see cref="EventModelLabelIndex"/>).
/// A member added to a descriptor that holds a type belongs here too; <c>LabelConsistencyTests</c> fails until it
/// is, by reflecting over the descriptors for every stored member that holds a type.
/// </remarks>
internal static class EventModelTypeMap
{
    /// <summary>The model with every stored type mapped. The rung is that of the slice, aggregate, tag or shape the type sits in.</summary>
    public static EventModelDescriptor Map(EventModelDescriptor model,
        Func<TypeDescriptor, EventModelProvenance, TypeDescriptor> map)
        => model with
        {
            Slices = model.Slices.Select(x => Map(x, map)).ToList(),
            Aggregates = model.Aggregates.Select(x =>
            {
                var rung = x.Provenance ?? EventModelProvenance.Declared;
                return x with
                {
                    Type = map(x.Type, rung),
                    AppliedEvents = all(x.AppliedEvents, rung, map),
                    IdentityType = one(x.IdentityType, rung, map),
                };
            }).ToList(),
            Tags = model.Tags.Select(x =>
            {
                var rung = x.Provenance ?? EventModelProvenance.Declared;
                return x with { Type = one(x.Type, rung, map), InnerType = one(x.InnerType, rung, map) };
            }).ToList(),
            Shapes = model.Shapes.Select(x =>
            {
                var rung = x.Provenance ?? EventModelProvenance.Declared;
                return x with
                {
                    Type = map(x.Type, rung),
                    Fields = x.Fields.Select(f => f with
                    {
                        Type = map(f.Type, rung),
                        Mapping = f.Mapping is null ? null : f.Mapping with { Source = map(f.Mapping.Source, rung) },
                    }).ToList(),
                };
            }).ToList(),
        };

    /// <summary>The slice with every stored type mapped. The rung is the slice's own, unattributed reading as declared.</summary>
    public static EventModelSliceDescriptor Map(EventModelSliceDescriptor slice,
        Func<TypeDescriptor, EventModelProvenance, TypeDescriptor> map)
    {
        var rung = slice.Provenance ?? EventModelProvenance.Declared;

        return slice with
        {
            TriggerType = one(slice.TriggerType, rung, map),
            CommandType = one(slice.CommandType, rung, map),
            HandlerType = one(slice.HandlerType, rung, map),
            EmittedEvents = all(slice.EmittedEvents, rung, map),
            ProjectionTypes = all(slice.ProjectionTypes, rung, map),
            ReadModelTypes = all(slice.ReadModelTypes, rung, map),
            AdditionalEntryPoints = slice.AdditionalEntryPoints
                .Select(x => x with { HandlerType = one(x.HandlerType, rung, map) }).ToList(),
            TriggerOrigin = slice.TriggerOrigin is null
                ? null
                : slice.TriggerOrigin with { ProjectionType = one(slice.TriggerOrigin.ProjectionType, rung, map) },
            AggregateTypes = all(slice.AggregateTypes, rung, map),
            PublishedMessages = all(slice.PublishedMessages, rung, map),
            Specifications = slice.Specifications
                .Select(x => x with { ResolvedTypes = all(x.ResolvedTypes, rung, map) }).ToList(),
            ConsumedEvents = all(slice.ConsumedEvents, rung, map),
            ReadsFrom = all(slice.ReadsFrom, rung, map),
            StartsStream = one(slice.StartsStream, rung, map),
            EmittedEventStreams = slice.EmittedEventStreams
                .Select(x => x with { Event = map(x.Event, rung), Aggregate = map(x.Aggregate, rung) }).ToList(),
            DeciderModel = one(slice.DeciderModel, rung, map),
            EventTags = slice.EventTags.Select(x => x with { Event = map(x.Event, rung) }).ToList(),
            Reads = slice.Reads.Select(x => x with { Type = map(x.Type, rung) }).ToList(),
            UntaggedProjections = all(slice.UntaggedProjections, rung, map),
            InferredHints = slice.InferredHints.Select(x => x with { Type = one(x.Type, rung, map) }).ToList(),
            ExternalEvents = slice.ExternalEvents.Select(x => x with { Event = map(x.Event, rung) }).ToList(),
            ElementDescriptions = slice.ElementDescriptions.Select(x => x with { Type = map(x.Type, rung) }).ToList(),
        };
    }

    private static TypeDescriptor? one(TypeDescriptor? type, EventModelProvenance rung,
        Func<TypeDescriptor, EventModelProvenance, TypeDescriptor> map)
        => type is null ? null : map(type, rung);

    private static IReadOnlyList<TypeDescriptor> all(IReadOnlyList<TypeDescriptor> types, EventModelProvenance rung,
        Func<TypeDescriptor, EventModelProvenance, TypeDescriptor> map)
        => types.Count == 0 ? types : types.Select(x => map(x, rung)).ToList();
}
