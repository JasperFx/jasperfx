using JasperFx.Descriptors;

namespace JasperFx.Events.EventModeling;

/// <summary>
/// Every <see cref="TypeDescriptor"/> an Event Model stores, rewritten through one function that also learns the
/// rung of the claim the type sits in. Computed members (elements, edges, links, the hotspots derived on read) are
/// left out: they are recomputed from these.
/// </summary>
/// <remarks>
/// What the label pass walks to give a type one label across the canvas (<see cref="EventModelLabelIndex"/>):
/// <see cref="Walk{TVisitor}(EventModelDescriptor, ref TVisitor)"/> to collect labels without allocating,
/// <c>Map</c> to stamp them. A member added to a descriptor that holds a type belongs in both;
/// <c>LabelConsistencyTests</c> fails until it is, by reflecting over the descriptors for every stored member that
/// holds a type.
/// </remarks>
internal static class EventModelTypeMap
{
    /// <summary>
    /// Show <paramref name="visitor"/> every stored type of <paramref name="model"/>, with the rung <c>Map</c> would
    /// give it, in the same order. Allocates nothing: a struct visitor stays on the stack, and lists are read by index.
    /// </summary>
    public static void Walk<TVisitor>(EventModelDescriptor model, ref TVisitor visitor)
        where TVisitor : IEventModelTypeVisitor
    {
        var slices = model.Slices;
        for (var i = 0; i < slices.Count; i++) Walk(slices[i], ref visitor);

        var aggregates = model.Aggregates;
        for (var i = 0; i < aggregates.Count; i++)
        {
            var aggregate = aggregates[i];
            var rung = aggregate.Provenance ?? EventModelProvenance.Declared;
            visitor.Visit(aggregate.Type, rung);
            all(aggregate.AppliedEvents, rung, ref visitor);
            one(aggregate.IdentityType, rung, ref visitor);
        }

        var tags = model.Tags;
        for (var i = 0; i < tags.Count; i++)
        {
            var tag = tags[i];
            var rung = tag.Provenance ?? EventModelProvenance.Declared;
            one(tag.Type, rung, ref visitor);
            one(tag.InnerType, rung, ref visitor);
        }

        var shapes = model.Shapes;
        for (var i = 0; i < shapes.Count; i++)
        {
            var shape = shapes[i];
            var rung = shape.Provenance ?? EventModelProvenance.Declared;
            visitor.Visit(shape.Type, rung);

            var fields = shape.Fields;
            for (var j = 0; j < fields.Count; j++)
            {
                var field = fields[j];
                visitor.Visit(field.Type, rung);
                if (field.Mapping is not null) visitor.Visit(field.Mapping.Source, rung);
                if (field.AccumulatedFrom is { } accumulated)
                {
                    for (var k = 0; k < accumulated.Count; k++) visitor.Visit(accumulated[k], rung);
                }
            }
        }

        // jasperfx#1438
        if (model.Messages is { } messages)
        {
            for (var i = 0; i < messages.Count; i++)
            {
                visitor.Visit(messages[i].MessageType, messages[i].Provenance ?? EventModelProvenance.Declared);
            }
        }
    }

    /// <summary>
    /// Show <paramref name="visitor"/> every stored type of <paramref name="slice"/>, with the slice's own rung
    /// (unattributed reads as declared), in the order <c>Map</c> maps them. Allocates nothing.
    /// </summary>
    public static void Walk<TVisitor>(EventModelSliceDescriptor slice, ref TVisitor visitor)
        where TVisitor : IEventModelTypeVisitor
    {
        var rung = slice.Provenance ?? EventModelProvenance.Declared;

        one(slice.TriggerType, rung, ref visitor);
        one(slice.CommandType, rung, ref visitor);
        one(slice.HandlerType, rung, ref visitor);
        all(slice.EmittedEvents, rung, ref visitor);
        all(slice.ProjectionTypes, rung, ref visitor);
        all(slice.ReadModelTypes, rung, ref visitor);

        var entryPoints = slice.AdditionalEntryPoints;
        for (var i = 0; i < entryPoints.Count; i++) one(entryPoints[i].HandlerType, rung, ref visitor);

        one(slice.TriggerOrigin?.ProjectionType, rung, ref visitor);
        all(slice.AggregateTypes, rung, ref visitor);
        all(slice.PublishedMessages, rung, ref visitor);

        var specifications = slice.Specifications;
        for (var i = 0; i < specifications.Count; i++) all(specifications[i].ResolvedTypes, rung, ref visitor);

        all(slice.ConsumedEvents, rung, ref visitor);
        all(slice.ReadsFrom, rung, ref visitor);
        one(slice.StartsStream, rung, ref visitor);

        var streams = slice.EmittedEventStreams;
        for (var i = 0; i < streams.Count; i++)
        {
            visitor.Visit(streams[i].Event, rung);
            visitor.Visit(streams[i].Aggregate, rung);
        }

        one(slice.DeciderModel, rung, ref visitor);

        var eventTags = slice.EventTags;
        for (var i = 0; i < eventTags.Count; i++) visitor.Visit(eventTags[i].Event, rung);

        var reads = slice.Reads;
        for (var i = 0; i < reads.Count; i++)
        {
            visitor.Visit(reads[i].Type, rung);
            all(reads[i].EventTypes, rung, ref visitor);

            // jasperfx#1445. What the code reads is the derived rung's claim, whichever rung won the read
            if (reads[i].DerivedEventTypes is { } derived) all(derived, EventModelProvenance.Derived, ref visitor);
        }

        all(slice.UntaggedProjections, rung, ref visitor);

        var readKeys = slice.ReadKeys;
        for (var i = 0; i < readKeys.Count; i++)
        {
            visitor.Visit(readKeys[i].ReadModel, rung);
            one(readKeys[i].Message, rung, ref visitor);
        }

        var hints = slice.InferredHints;
        for (var i = 0; i < hints.Count; i++) one(hints[i].Type, rung, ref visitor);

        var externals = slice.ExternalEvents;
        for (var i = 0; i < externals.Count; i++) visitor.Visit(externals[i].Event, rung);

        var descriptions = slice.ElementDescriptions;
        for (var i = 0; i < descriptions.Count; i++) visitor.Visit(descriptions[i].Type, rung);
    }

    private static void one<TVisitor>(TypeDescriptor? type, EventModelProvenance rung, ref TVisitor visitor)
        where TVisitor : IEventModelTypeVisitor
    {
        if (type is not null) visitor.Visit(type, rung);
    }

    private static void all<TVisitor>(IReadOnlyList<TypeDescriptor> types, EventModelProvenance rung, ref TVisitor visitor)
        where TVisitor : IEventModelTypeVisitor
    {
        for (var i = 0; i < types.Count; i++) visitor.Visit(types[i], rung);
    }

    /// <summary>The model with every stored type mapped. The rung is that of the slice, aggregate, tag, shape or message the type sits in.</summary>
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
                        AccumulatedFrom = f.AccumulatedFrom is null ? null : all(f.AccumulatedFrom, rung, map),
                    }).ToList(),
                };
            }).ToList(),
            // jasperfx#1438
            Messages = model.Messages?.Select(x =>
                x with { MessageType = map(x.MessageType, x.Provenance ?? EventModelProvenance.Declared) }).ToList(),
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
            Reads = slice.Reads.Select(x => x with
            {
                Type = map(x.Type, rung),
                EventTypes = all(x.EventTypes, rung, map),
                DerivedEventTypes = x.DerivedEventTypes is null ? null : all(x.DerivedEventTypes, EventModelProvenance.Derived, map),
            }).ToList(),
            UntaggedProjections = all(slice.UntaggedProjections, rung, map),
            ReadKeys = slice.ReadKeys.Select(x => x with { ReadModel = map(x.ReadModel, rung), Message = one(x.Message, rung, map) }).ToList(),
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

/// <summary>
/// Sees each <see cref="TypeDescriptor"/> an Event Model stores, with the rung of the claim it sits in
/// (<see cref="EventModelTypeMap.Walk{TVisitor}(EventModelDescriptor, ref TVisitor)"/>). Implement it on a struct
/// to walk without allocating.
/// </summary>
internal interface IEventModelTypeVisitor
{
    void Visit(TypeDescriptor type, EventModelProvenance rung);
}
