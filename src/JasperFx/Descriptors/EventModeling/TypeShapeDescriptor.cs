using JasperFx.Descriptors;

namespace JasperFx.Events.EventModeling;

/// <summary>
/// The fields of one modelled type — a command, an event, a read model, an aggregate (jasperfx#1299). Model
/// level, on <see cref="EventModelDescriptor.Shapes"/>, because one type appears in many slices.
/// </summary>
/// <remarks>
/// <para>
/// <b>The disagreement rule.</b> Once the type exists in code, a declared field with no derived counterpart is a
/// <see cref="HotspotOrigin.SourceDisagreement"/> on <see cref="EventModelRole.Fields"/>; a derived field the
/// declaration lacks is not, because code may carry more. The declared field's <see cref="FieldDescriptor.Mapping"/>,
/// <see cref="FieldDescriptor.Tag"/> and <see cref="FieldDescriptor.Description"/> travel onto the derived field,
/// as a stream lane travels onto a derived event.
/// </para>
/// <para>
/// <b>Labels.</b> A field's <see cref="FieldDescriptor.Label"/> survives a merge from either side. Two different
/// labels keep the declared one, else the higher rung's, else the first, and the loser is a
/// <see cref="HotspotOrigin.SourceDisagreement"/> on <see cref="EventModelRole.Fields"/>
/// (<see cref="HotspotDescriptor.LabelDisagreement"/>).
/// </para>
/// </remarks>
/// <param name="Type">The modelled type.</param>
/// <param name="Fields">Its fields, in declaration order.</param>
public sealed record TypeShapeDescriptor(TypeDescriptor Type, IReadOnlyList<FieldDescriptor> Fields)
{
    /// <summary>The fields, in declaration order. Never null (jasperfx#807's treatment).</summary>
    public IReadOnlyList<FieldDescriptor> Fields { get; init; } = Fields ?? Array.Empty<FieldDescriptor>();

    /// <summary>
    /// Which rung of the provenance ladder described this shape. Null means unattributed, read as
    /// <see cref="EventModelProvenance.Declared"/>. Stamped by <see cref="EventModelDescriptor.WithProvenance"/>;
    /// the source generator stamps <see cref="EventModelProvenance.Derived"/> itself.
    /// </summary>
    public EventModelProvenance? Provenance { get; init; }

    /// <summary>The field named <paramref name="name"/>, matched case-insensitively, or null.</summary>
    public FieldDescriptor? Find(string name)
        => Fields.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Fold another source's shape of the <em>same</em> type into this one: the higher rung's fields, with the
    /// lower rung's declared-only detail carried onto matching fields, and every lower-rung field the higher
    /// rung lacks reported through <paramref name="disagreement"/>. Same-rung shapes union by field name,
    /// first wins.
    /// </summary>
    public TypeShapeDescriptor Merge(TypeShapeDescriptor other, Action<HotspotDescriptor>? disagreement = null)
    {
        if (!EventModelSliceDescriptor.SameType(Type, other.Type))
        {
            throw new ArgumentException(
                $"Cannot merge the shape of {other.Type.Name} into the shape of {Type.Name}; shapes merge by type.",
                nameof(other));
        }

        var mine = Provenance ?? EventModelProvenance.Declared;
        var theirs = other.Provenance ?? EventModelProvenance.Declared;

        // A real type replaces a declaration in place, as the aggregates do (jasperfx#958).
        var type = string.IsNullOrEmpty(Type.AssemblyName) && !string.IsNullOrEmpty(other.Type.AssemblyName)
            ? other.Type
            : Type;

        // The type's Event Model label survives whichever side's type was kept. The model merge settles two
        // different ones across every copy of the type.
        if (string.IsNullOrWhiteSpace(type.Label))
        {
            var label = ReferenceEquals(type, Type) ? other.Type.Label : Type.Label;
            if (!string.IsNullOrWhiteSpace(label)) type = type with { Label = label };
        }

        if (mine == theirs)
        {
            var fields = Fields.ToList();
            foreach (var field in other.Fields)
            {
                var index = fields.FindIndex(x => string.Equals(x.Name, field.Name, StringComparison.OrdinalIgnoreCase));
                if (index < 0) fields.Add(field);
                else fields[index] = carryOver(type, fields[index], mine, field, theirs, disagreement);
            }

            return this with { Type = type, Fields = fields, Provenance = Provenance ?? other.Provenance };
        }

        var winner = theirs.Outranks(mine) ? other : this;
        var loser = ReferenceEquals(winner, this) ? other : this;
        var winnerRung = ReferenceEquals(winner, this) ? mine : theirs;
        var loserRung = ReferenceEquals(winner, this) ? theirs : mine;

        var merged = winner.Fields.ToList();
        var missing = new List<string>();
        foreach (var field in loser.Fields)
        {
            var index = merged.FindIndex(x => string.Equals(x.Name, field.Name, StringComparison.OrdinalIgnoreCase));
            if (index < 0)
            {
                missing.Add(field.Name);
                continue;
            }

            merged[index] = carryOver(type, merged[index], winnerRung, field, loserRung, disagreement);
        }

        if (missing.Count > 0 && disagreement is not null)
        {
            var kept = new EventModelClaim(winnerRung, string.Join(", ", winner.Fields.Select(x => x.Name)));
            var dropped = new EventModelClaim(loserRung, string.Join(", ", missing));
            var hotspot = HotspotDescriptor.SourceDisagreement(EventModelRole.Fields, kept, dropped);

            disagreement(hotspot with
            {
                Text = $"{EventModelRole.Fields} of {type.Name}: {kept.Claimant} claims {kept.Value}; " +
                       $"{dropped.Claimant} also declares {dropped.Value}, which {kept.Claimant} lacks",
            });
        }

        return new TypeShapeDescriptor(type, merged) { Provenance = winner.Provenance ?? loser.Provenance };
    }

    /// <summary>
    /// The declared-only detail a lower-rung field carries onto the one that won: a mapping, what it is
    /// accumulated from, a tag, a description — nothing the code could have said. And its Event Model label, settled as labels are.
    /// </summary>
    private static FieldDescriptor carryOver(TypeDescriptor type, FieldDescriptor kept, EventModelProvenance keptRung,
        FieldDescriptor from, EventModelProvenance fromRung, Action<HotspotDescriptor>? disagreement)
        => kept with
        {
            Mapping = kept.Mapping ?? from.Mapping,
            AccumulatedFrom = accumulatedFrom(kept.AccumulatedFrom, from.AccumulatedFrom),
            Tag = kept.Tag ?? from.Tag,
            Description = richer(kept.Description, from.Description),
            Generated = kept.Generated || from.Generated,
            Pii = kept.Pii || from.Pii,
            Label = label(type, kept, keptRung, from, fromRung, disagreement),
        };

    // jasperfx#1431. Declared-only, like a mapping: both sides' sources, the kept side's first
    private static IReadOnlyList<TypeDescriptor>? accumulatedFrom(IReadOnlyList<TypeDescriptor>? kept,
        IReadOnlyList<TypeDescriptor>? from)
    {
        if (from is null || from.Count == 0) return kept;
        if (kept is null || kept.Count == 0) return from;

        var merged = kept.ToList();
        foreach (var source in from)
        {
            if (!merged.Any(x => EventModelSliceDescriptor.SameType(x, source))) merged.Add(source);
        }

        return merged;
    }

    /// <summary>
    /// A field's label after a merge: whichever side has one, and of two different ones the declared label, else the
    /// higher rung's, else the first (<see cref="EventModelLabels.WinsOver"/>), with the loser recorded on
    /// <see cref="EventModelRole.Fields"/>.
    /// </summary>
    private static string? label(TypeDescriptor type, FieldDescriptor kept, EventModelProvenance keptRung,
        FieldDescriptor from, EventModelProvenance fromRung, Action<HotspotDescriptor>? disagreement)
    {
        if (string.IsNullOrWhiteSpace(kept.Label)) return string.IsNullOrWhiteSpace(from.Label) ? kept.Label : from.Label;
        if (string.IsNullOrWhiteSpace(from.Label) || string.Equals(kept.Label, from.Label, StringComparison.Ordinal))
        {
            return kept.Label;
        }

        var keptClaim = new EventModelClaim(keptRung, EventModelLabels.Quoted(kept.Label));
        var fromClaim = new EventModelClaim(fromRung, EventModelLabels.Quoted(from.Label));
        var fromWins = EventModelLabels.WinsOver(fromRung, keptRung);

        disagreement?.Invoke(HotspotDescriptor.LabelDisagreement($"{type.Name}.{kept.Name}",
            fromWins ? fromClaim : keptClaim, fromWins ? keptClaim : fromClaim, EventModelRole.Fields));

        return fromWins ? from.Label : kept.Label;
    }

    private static string? richer(string? first, string? second)
    {
        if (string.IsNullOrWhiteSpace(first)) return second;
        if (string.IsNullOrWhiteSpace(second)) return first;
        return second!.Length > first!.Length ? second : first;
    }

    // A record compares a collection member by reference (the jasperfx#853 lesson); a wire descriptor wants
    // value equality so a round trip equals what went in.

    /// <summary>Value equality, comparing <see cref="Fields"/> element-wise.</summary>
    public bool Equals(TypeShapeDescriptor? other)
        => other is not null && Type == other.Type && Provenance == other.Provenance && Fields.SequenceEqual(other.Fields);

    /// <inheritdoc />
    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Type);
        hash.Add(Provenance);
        foreach (var field in Fields) hash.Add(field);
        return hash.ToHashCode();
    }
}
