using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Text;
using JasperFx.Descriptors;

namespace JasperFx.Events.EventModeling;

/// <summary>How a board title was resolved against the types an <see cref="EventModelLabelLookup"/> knows (jasperfx#1370).</summary>
public enum EventModelTitleResolution
{
    /// <summary>
    /// Nothing the lookup knows carries a label, and the title is no known name: an import infers a name from the
    /// title, as it always has, and says nothing. A model without labels always resolves this way.
    /// </summary>
    NotLabelled,

    /// <summary>The title is the label of exactly one type, or of one field of the type: use that type or member.</summary>
    Label,

    /// <summary>
    /// The title is the code name of a known type or field, spaces and punctuation aside (<c>Claim reported</c> is
    /// <c>ClaimReported</c>): use it. A board in the code's language, and the stub an earlier import wrote from an
    /// unmatched title, resolve this way.
    /// </summary>
    Name,

    /// <summary>
    /// More than one type, or more than one field of the type, carries the title as its label. No guess: an import
    /// infers a name from the title and calls the title out.
    /// </summary>
    Ambiguous,

    /// <summary>
    /// The lookup holds labels, and none of them is the title, nor is any known name: an import infers a name from the
    /// title and calls the title out.
    /// </summary>
    Unmatched,
}

/// <summary>The codes of the callouts a title resolution asks an import to report (jasperfx#1370).</summary>
public static class EventModelTitleCallouts
{
    /// <summary>A card or field title matches no label and no name, in a model whose code carries labels.</summary>
    public const string NoLabel = "title-matches-no-label";

    /// <summary>A card or field title is the label of more than one type, or of more than one field of one type.</summary>
    public const string Ambiguous = "title-label-ambiguous";
}

/// <summary>What a card title resolved to: the code type to use, or why there is none (jasperfx#1370).</summary>
/// <param name="Title">The board's title, as the board gave it.</param>
/// <param name="Resolution">How it resolved.</param>
/// <param name="Candidates">
/// The matching type for <see cref="EventModelTitleResolution.Label"/> and <see cref="EventModelTitleResolution.Name"/>;
/// every type carrying the label for <see cref="EventModelTitleResolution.Ambiguous"/>; otherwise empty.
/// </param>
public sealed record EventModelTypeMatch(string Title, EventModelTitleResolution Resolution, IReadOnlyList<TypeDescriptor> Candidates)
{
    /// <summary>The code type the title names, or null when the import infers a name from the title.</summary>
    public TypeDescriptor? Type => IsResolved ? Candidates[0] : null;

    /// <summary>Whether the title names a known type, by its label or by its name.</summary>
    public bool IsResolved => Resolution is EventModelTitleResolution.Label or EventModelTitleResolution.Name;

    /// <summary>The callout code an import reports for this title (<see cref="EventModelTitleCallouts"/>), or null for none.</summary>
    public string? CalloutCode => Resolution switch
    {
        EventModelTitleResolution.Unmatched => EventModelTitleCallouts.NoLabel,
        EventModelTitleResolution.Ambiguous => EventModelTitleCallouts.Ambiguous,
        _ => null,
    };

    /// <summary>The callout's text, naming the title, or null for none.</summary>
    public string? Callout => Resolution switch
    {
        EventModelTitleResolution.Unmatched =>
            $"No type is labelled {EventModelLabels.Quoted(Title)}, so its name comes from the title. If the type exists " +
            $"under another name, give it [EventModelLabel({EventModelLabels.Quoted(Title)})] and import again.",
        EventModelTitleResolution.Ambiguous =>
            $"{EventModelLabels.Quoted(Title)} is the label of {EventModelLabelLookup.Join(Candidates.Select(x => x.FullName))}, " +
            "so the import does not choose one and its name comes from the title. Give each type its own label.",
        _ => null,
    };
}

/// <summary>What a field title resolved to: the member of the type to use, or why there is none (jasperfx#1370).</summary>
/// <param name="Type">The type the field belongs to, as the lookup was asked.</param>
/// <param name="Title">The board's field title, as the board gave it.</param>
/// <param name="Resolution">How it resolved.</param>
/// <param name="Candidates">
/// The matching member for <see cref="EventModelTitleResolution.Label"/> and <see cref="EventModelTitleResolution.Name"/>;
/// every member carrying the label for <see cref="EventModelTitleResolution.Ambiguous"/>; otherwise empty.
/// </param>
public sealed record EventModelFieldMatch(string Type, string Title, EventModelTitleResolution Resolution, IReadOnlyList<string> Candidates)
{
    /// <summary>The member the title names, or null when the import infers a name from the title.</summary>
    public string? Member => IsResolved ? Candidates[0] : null;

    /// <summary>Whether the title names a known member, by its label or by its name.</summary>
    public bool IsResolved => Resolution is EventModelTitleResolution.Label or EventModelTitleResolution.Name;

    /// <summary>The callout code an import reports for this title (<see cref="EventModelTitleCallouts"/>), or null for none.</summary>
    public string? CalloutCode => Resolution switch
    {
        EventModelTitleResolution.Unmatched => EventModelTitleCallouts.NoLabel,
        EventModelTitleResolution.Ambiguous => EventModelTitleCallouts.Ambiguous,
        _ => null,
    };

    /// <summary>The callout's text, naming the type and the title, or null for none.</summary>
    public string? Callout => Resolution switch
    {
        EventModelTitleResolution.Unmatched =>
            $"No field of {Type} is labelled {EventModelLabels.Quoted(Title)}, so its name comes from the title. If the " +
            $"field exists under another name, give it [EventModelLabel({EventModelLabels.Quoted(Title)})] and import again.",
        EventModelTitleResolution.Ambiguous =>
            $"{EventModelLabels.Quoted(Title)} is the label of {EventModelLabelLookup.Join(Candidates.Select(x => $"{Type}.{x}"))}, " +
            "so the import does not choose one and its name comes from the title. Give each field its own label.",
        _ => null,
    };
}

/// <summary>What an enum value's title resolved to: the member of the enum to use, or why there is none (jasperfx#1375).</summary>
/// <param name="Type">The enum the value belongs to, as the lookup was asked.</param>
/// <param name="Title">The board's value, as the board gave it.</param>
/// <param name="Resolution">How it resolved.</param>
/// <param name="Candidates">
/// The matching member for <see cref="EventModelTitleResolution.Label"/> and <see cref="EventModelTitleResolution.Name"/>;
/// every member carrying the label for <see cref="EventModelTitleResolution.Ambiguous"/>; otherwise empty.
/// </param>
public sealed record EventModelMemberMatch(string Type, string Title, EventModelTitleResolution Resolution, IReadOnlyList<string> Candidates)
{
    /// <summary>The enum member the title names, or null when the import takes the value from the title.</summary>
    public string? Member => IsResolved ? Candidates[0] : null;

    /// <summary>Whether the title names a known member, by its label or by its name.</summary>
    public bool IsResolved => Resolution is EventModelTitleResolution.Label or EventModelTitleResolution.Name;

    /// <summary>The callout code an import reports for this title (<see cref="EventModelTitleCallouts"/>), or null for none.</summary>
    public string? CalloutCode => Resolution switch
    {
        EventModelTitleResolution.Unmatched => EventModelTitleCallouts.NoLabel,
        EventModelTitleResolution.Ambiguous => EventModelTitleCallouts.Ambiguous,
        _ => null,
    };

    /// <summary>The callout's text, naming the enum and the title, or null for none.</summary>
    public string? Callout => Resolution switch
    {
        EventModelTitleResolution.Unmatched =>
            $"No member of {Type} is labelled {EventModelLabels.Quoted(Title)}, so the value comes from the title. If the " +
            $"member exists under another name, give it [EventModelLabel({EventModelLabels.Quoted(Title)})] and import again.",
        EventModelTitleResolution.Ambiguous =>
            $"{EventModelLabels.Quoted(Title)} is the label of {EventModelLabelLookup.Join(Candidates.Select(x => $"{Type}.{x}"))}, " +
            "so the import does not choose one and the value comes from the title. Give each member its own label.",
        _ => null,
    };
}

/// <summary>
/// Resolves the titles on a board written in the domain's language to the code types and members that carry those
/// titles as their Event Model labels (jasperfx#1370), so an import of a German board into English code uses
/// <c>ClaimReported</c> for the card titled <c>Schaden gemeldet</c> instead of inventing <c>SchadenGemeldet</c>.
/// </summary>
/// <remarks>
/// <para>
/// <b>Format neutral.</b> The importers of eventmodelers.ai boards (EM Spec <c>config.json</c> and emlang), dcb.events
/// Playground models and ESDM documents each read titles their own way; every one of them asks this lookup before it
/// infers a type name from a title, and reports the callout a match asks for.
/// </para>
/// <para>
/// <b>What it knows.</b> Fill it from an assembled <see cref="EventModelDescriptor"/> (every type it stores, and the
/// fields of its shapes), from CLR types, or one declaration at a time, as an import does from the source files it
/// scans. Unlabelled types and fields count too: their names resolve a title spelled like the code
/// (<see cref="EventModelTitleResolution.Name"/>), which keeps a re-import of a stub the import wrote from an unmatched
/// title quiet.
/// </para>
/// <para>
/// <b>Matching.</b> A title matches a label after both are trimmed, Unicode-normalised (NFC) and have their runs of
/// white space collapsed, in three passes that each stop at the first pass with a match: exactly, then ignoring case,
/// then by letters and digits alone, ignoring case, so the identifier <c>KursDefiniert</c> a dcb.events model uses
/// matches the label <c>Kurs definiert</c>. A label on two types in the deciding pass is
/// <see cref="EventModelTitleResolution.Ambiguous"/>, never a guess. A title matches a name when their letters and
/// digits are the same, ignoring case. A label wins over a name.
/// </para>
/// <para>
/// <b>Enum values.</b> <see cref="ResolveMember(TypeDescriptor, string)"/> resolves a value written on the board
/// ("Status: Abgeschlossen") to the enum member labelled with it (jasperfx#1375), with the same outcomes, callouts and
/// matching. A descriptor carries only the labelled members (<see cref="TypeDescriptor.MemberLabels"/>); a CLR enum
/// added with <see cref="AddType(Type)"/> brings every member, so its unlabelled members resolve by name too. An enum
/// that is only the type of a shape's field is no card: <see cref="ResolveType"/> never offers it. A
/// <c>[Flags]</c> value is resolved one member at a time: the lookup never splits a title such as
/// <c>Lesen, Schreiben</c>, because how a board writes a combination depends on its format, so the importer splits it
/// and resolves each part.
/// </para>
/// <para>
/// <b>Without labels nothing changes.</b> When nothing the lookup knows carries a label, a title that is no known name
/// resolves to <see cref="EventModelTitleResolution.NotLabelled"/>, with no callout, and the import infers as before.
/// </para>
/// <para>
/// Types are matched the way <see cref="EventModelSliceDescriptor.SameType"/> matches them: a real type by its full
/// name, a declaration (no assembly) by its name. A declaration counts as the real type of its name when the lookup
/// knows exactly one, so the same type from a declared and a derived source is one candidate, not two.
/// </para>
/// </remarks>
public sealed class EventModelLabelLookup
{
    private sealed class Entry(TypeDescriptor type)
    {
        public TypeDescriptor Type { get; set; } = type;
        public HashSet<string> Labels { get; } = new(StringComparer.Ordinal);

        // Member name -> its labels. A member with no label is still known, for matching by name
        public Dictionary<string, HashSet<string>> Fields { get; } = new(StringComparer.Ordinal);

        // Enum member name -> its labels, the same way (jasperfx#1375)
        public Dictionary<string, HashSet<string>> Members { get; } = new(StringComparer.Ordinal);

        // A type a card can stand for. An enum known only as the type of a shape's field holds members and is no card
        public bool Card { get; set; }
    }

    private readonly struct Collector(EventModelLabelLookup lookup) : IEventModelTypeVisitor
    {
        public void Visit(TypeDescriptor type, EventModelProvenance rung) => lookup.AddType(type);
    }

    // Real types by full name, declarations by name
    private readonly Dictionary<string, Entry> _real = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Entry> _declared = new(StringComparer.Ordinal);

    /// <summary>A lookup of every type <paramref name="model"/> stores, with its label, and the fields of its shapes.</summary>
    public static EventModelLabelLookup For(EventModelDescriptor model) => new EventModelLabelLookup().Add(model);

    /// <summary>Whether any type, field or enum member the lookup knows carries a label.</summary>
    public bool HasLabels => entries().Any(x =>
        x.Labels.Count > 0 || x.Fields.Values.Any(f => f.Count > 0) || x.Members.Values.Any(m => m.Count > 0));

    /// <summary>Every type the lookup knows, with the label it carries if any.</summary>
    public IReadOnlyList<TypeDescriptor> Types => cards().Select(x => x.Type).ToList();

    /// <summary>
    /// Every type <paramref name="model"/> stores, with its label (slices, aggregates, tags and shapes), every field of
    /// its shapes, with its label, and the labelled members of every enum among them.
    /// </summary>
    public EventModelLabelLookup Add(EventModelDescriptor model)
    {
        ArgumentNullException.ThrowIfNull(model);

        // The shapes' field types are value types and the like, not cards: only the shape's own type is added
        var collector = new Collector(this);
        EventModelTypeMap.Walk(model with { Shapes = Array.Empty<TypeShapeDescriptor>() }, ref collector);

        foreach (var shape in model.Shapes) AddShape(shape);

        return this;
    }

    /// <summary>
    /// A type, with its <see cref="TypeDescriptor.Label"/> if it has one, and for an enum, its labelled members
    /// (<see cref="TypeDescriptor.MemberLabels"/>).
    /// </summary>
    public EventModelLabelLookup AddType(TypeDescriptor type)
    {
        ArgumentNullException.ThrowIfNull(type);
        var entry = entryFor(type, card: true);
        addLabel(entry.Labels, type.Label);
        addMemberLabels(type);
        return this;
    }

    /// <summary>
    /// A type declared in source, by name, with the label its <c>[EventModelLabel]</c> gives it, if any: what an import
    /// finds in the files it scans. Matched to a real type by name.
    /// </summary>
    /// <param name="name">The type's name, as the code declares it.</param>
    /// <param name="label">Its label, or null.</param>
    /// <param name="fullName">Its namespace-qualified name, if known, for the callouts.</param>
    public EventModelLabelLookup AddType(string name, string? label, string? fullName = null)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("A type needs a name", nameof(name));
        return AddType(new TypeDescriptor(name.Trim(), string.IsNullOrWhiteSpace(fullName) ? name.Trim() : fullName.Trim(), string.Empty)
        {
            Label = label,
        });
    }

    /// <summary>
    /// A CLR type, with its label, and its public properties and fields with theirs; a positional record parameter's
    /// label counts for the property of its name, as the field shapes read it. For an enum, every member instead, with
    /// its label if any, so an unlabelled member resolves by name.
    /// </summary>
    public EventModelLabelLookup AddType(
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties |
                                    DynamicallyAccessedMemberTypes.PublicFields |
                                    DynamicallyAccessedMemberTypes.PublicConstructors)]
        Type type)
    {
        ArgumentNullException.ThrowIfNull(type);

        var descriptor = TypeDescriptor.For(type);
        AddType(descriptor);

        if (type.IsEnum)
        {
            // The members are the public static fields; the instance field value__ is no member a board names
            foreach (var member in type.GetFields(BindingFlags.Public | BindingFlags.Static))
            {
                AddMember(descriptor, member.Name, descriptor.MemberLabels?.GetValueOrDefault(member.Name));
            }

            return this;
        }

        var parameters = type.GetConstructors().SelectMany(x => x.GetParameters()).ToList();
        var members = type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(x => x.GetIndexParameters().Length == 0)
            .Cast<MemberInfo>()
            .Concat(type.GetFields(BindingFlags.Public | BindingFlags.Instance));

        foreach (var member in members)
        {
            var label = EventModelLabels.Of(member)
                        ?? parameters.Where(x => string.Equals(x.Name, member.Name, StringComparison.OrdinalIgnoreCase))
                            .Select(EventModelLabels.Of)
                            .FirstOrDefault(x => x is not null);

            AddField(descriptor, member.Name, label);
        }

        return this;
    }

    /// <summary>
    /// A shape's type and every field of it, with their labels, and the labelled members of a field's enum type. The
    /// field's type is no card.
    /// </summary>
    public EventModelLabelLookup AddShape(TypeShapeDescriptor shape)
    {
        ArgumentNullException.ThrowIfNull(shape);
        AddType(shape.Type);
        foreach (var field in shape.Fields)
        {
            AddField(shape.Type, field.Name, field.Label);
            addMemberLabels(field.Type);
        }

        return this;
    }

    /// <summary>A field of <paramref name="type"/>, with its label if any.</summary>
    public EventModelLabelLookup AddField(TypeDescriptor type, string member, string? label)
    {
        ArgumentNullException.ThrowIfNull(type);
        if (string.IsNullOrWhiteSpace(member)) throw new ArgumentException("A field needs a name", nameof(member));

        addLabel(labelsOf(entryFor(type, card: true).Fields, member), label);
        return this;
    }

    /// <summary>A field of the type declared in source as <paramref name="type"/>, with its label if any.</summary>
    public EventModelLabelLookup AddField(string type, string member, string? label)
    {
        if (string.IsNullOrWhiteSpace(type)) throw new ArgumentException("A field needs its type's name", nameof(type));
        return AddField(new TypeDescriptor(type.Trim(), type.Trim(), string.Empty), member, label);
    }

    /// <summary>
    /// A member of the enum <paramref name="type"/>, with its label if any (jasperfx#1375): what an import finds in the
    /// files it scans. Adding the member alone makes the enum no card.
    /// </summary>
    public EventModelLabelLookup AddMember(TypeDescriptor type, string member, string? label)
    {
        ArgumentNullException.ThrowIfNull(type);
        if (string.IsNullOrWhiteSpace(member)) throw new ArgumentException("An enum member needs a name", nameof(member));

        addLabel(labelsOf(entryFor(type, card: false).Members, member), label);
        return this;
    }

    /// <summary>A member of the enum declared in source as <paramref name="type"/>, with its label if any.</summary>
    public EventModelLabelLookup AddMember(string type, string member, string? label)
    {
        if (string.IsNullOrWhiteSpace(type)) throw new ArgumentException("An enum member needs its enum's name", nameof(type));
        return AddMember(new TypeDescriptor(type.Trim(), type.Trim(), string.Empty), member, label);
    }

    /// <summary>
    /// The code type a card titled <paramref name="title"/> stands for: the one type labelled with it, else the type
    /// of that name. See <see cref="EventModelTitleResolution"/> for what an import does with each outcome.
    /// </summary>
    public EventModelTypeMatch ResolveType(string title)
    {
        ArgumentNullException.ThrowIfNull(title);
        var all = cards();

        var labelled = matchLabel(title, all, x => x.Labels);
        if (labelled.Count == 1) return new EventModelTypeMatch(title, EventModelTitleResolution.Label, [labelled[0].Type]);
        if (labelled.Count > 1)
        {
            return new EventModelTypeMatch(title, EventModelTitleResolution.Ambiguous,
                labelled.Select(x => x.Type).OrderBy(x => x.FullName, StringComparer.Ordinal).ToList());
        }

        var key = nameKey(title);
        if (key.Length > 0)
        {
            var named = all.Where(x => nameKey(x.Type.Name) == key).ToList();
            if (named.Count > 0) return new EventModelTypeMatch(title, EventModelTitleResolution.Name, [named[0].Type]);
        }

        return new EventModelTypeMatch(title,
            all.Any(x => x.Labels.Count > 0) ? EventModelTitleResolution.Unmatched : EventModelTitleResolution.NotLabelled, []);
    }

    /// <summary>
    /// The member of <paramref name="type"/> a field titled <paramref name="title"/> stands for: the one member labelled
    /// with it, else the member of that name. A type whose fields carry no label never calls a title out.
    /// </summary>
    public EventModelFieldMatch ResolveField(TypeDescriptor type, string title)
    {
        ArgumentNullException.ThrowIfNull(type);
        ArgumentNullException.ThrowIfNull(title);

        var entry = find(type);
        if (entry is null) return new EventModelFieldMatch(type.Name, title, EventModelTitleResolution.NotLabelled, []);

        var fields = entry.Fields.Select(x => (Member: x.Key, Labels: x.Value)).ToList();
        var labelled = matchLabel(title, fields, x => x.Labels);
        if (labelled.Count == 1) return new EventModelFieldMatch(entry.Type.Name, title, EventModelTitleResolution.Label, [labelled[0].Member]);
        if (labelled.Count > 1)
        {
            return new EventModelFieldMatch(entry.Type.Name, title, EventModelTitleResolution.Ambiguous,
                labelled.Select(x => x.Member).OrderBy(x => x, StringComparer.Ordinal).ToList());
        }

        var key = nameKey(title);
        if (key.Length > 0)
        {
            var named = fields.FirstOrDefault(x => nameKey(x.Member) == key);
            if (named.Member is not null) return new EventModelFieldMatch(entry.Type.Name, title, EventModelTitleResolution.Name, [named.Member]);
        }

        return new EventModelFieldMatch(entry.Type.Name, title,
            fields.Any(x => x.Labels.Count > 0) ? EventModelTitleResolution.Unmatched : EventModelTitleResolution.NotLabelled, []);
    }

    /// <summary>The member of the type named <paramref name="type"/> a field titled <paramref name="title"/> stands for.</summary>
    public EventModelFieldMatch ResolveField(string type, string title)
    {
        if (string.IsNullOrWhiteSpace(type)) throw new ArgumentException("A field needs its type's name", nameof(type));
        return ResolveField(new TypeDescriptor(type.Trim(), type.Trim(), string.Empty), title);
    }

    /// <summary>
    /// The member of the enum <paramref name="type"/> a value titled <paramref name="title"/> stands for: the one member
    /// labelled with it, else the member of that name (jasperfx#1375). An enum whose members carry no label never calls
    /// a title out. One title is one member: a <c>[Flags]</c> combination is split by the caller.
    /// </summary>
    public EventModelMemberMatch ResolveMember(TypeDescriptor type, string title)
    {
        ArgumentNullException.ThrowIfNull(type);
        ArgumentNullException.ThrowIfNull(title);

        var entry = find(type);
        if (entry is null) return new EventModelMemberMatch(type.Name, title, EventModelTitleResolution.NotLabelled, []);

        var members = entry.Members.Select(x => (Member: x.Key, Labels: x.Value)).ToList();
        var labelled = matchLabel(title, members, x => x.Labels);
        if (labelled.Count == 1) return new EventModelMemberMatch(entry.Type.Name, title, EventModelTitleResolution.Label, [labelled[0].Member]);
        if (labelled.Count > 1)
        {
            return new EventModelMemberMatch(entry.Type.Name, title, EventModelTitleResolution.Ambiguous,
                labelled.Select(x => x.Member).OrderBy(x => x, StringComparer.Ordinal).ToList());
        }

        var key = nameKey(title);
        if (key.Length > 0)
        {
            var named = members.FirstOrDefault(x => nameKey(x.Member) == key);
            if (named.Member is not null) return new EventModelMemberMatch(entry.Type.Name, title, EventModelTitleResolution.Name, [named.Member]);
        }

        return new EventModelMemberMatch(entry.Type.Name, title,
            members.Any(x => x.Labels.Count > 0) ? EventModelTitleResolution.Unmatched : EventModelTitleResolution.NotLabelled, []);
    }

    /// <summary>The member of the enum named <paramref name="type"/> a value titled <paramref name="title"/> stands for.</summary>
    public EventModelMemberMatch ResolveMember(string type, string title)
    {
        if (string.IsNullOrWhiteSpace(type)) throw new ArgumentException("An enum member needs its enum's name", nameof(type));
        return ResolveMember(new TypeDescriptor(type.Trim(), type.Trim(), string.Empty), title);
    }

    internal static string Join(IEnumerable<string> names)
    {
        var list = names.ToList();
        return list.Count switch
        {
            0 => string.Empty,
            1 => list[0],
            _ => string.Join(", ", list.Take(list.Count - 1)) + " and " + list[^1],
        };
    }

    private void addMemberLabels(TypeDescriptor type)
    {
        if (type.MemberLabels is not { Count: > 0 } labels) return;
        foreach (var (member, label) in labels) AddMember(type, member, label);
    }

    private static HashSet<string> labelsOf(Dictionary<string, HashSet<string>> map, string member)
    {
        if (!map.TryGetValue(member.Trim(), out var labels))
        {
            labels = new HashSet<string>(StringComparer.Ordinal);
            map[member.Trim()] = labels;
        }

        return labels;
    }

    private Entry entryFor(TypeDescriptor type, bool card)
    {
        var real = !string.IsNullOrEmpty(type.AssemblyName);
        var map = real ? _real : _declared;
        var key = real ? type.FullName : type.Name;

        if (!map.TryGetValue(key, out var entry))
        {
            entry = new Entry(type);
            map[key] = entry;
        }
        else if (string.IsNullOrWhiteSpace(entry.Type.Label) && !string.IsNullOrWhiteSpace(type.Label))
        {
            entry.Type = entry.Type with { Label = type.Label };
        }

        entry.Card |= card;
        return entry;
    }

    private Entry? find(TypeDescriptor type)
    {
        var all = resolvedEntries();
        if (!string.IsNullOrEmpty(type.AssemblyName))
        {
            var real = all.FirstOrDefault(x =>
                !string.IsNullOrEmpty(x.Type.AssemblyName) && string.Equals(x.Type.FullName, type.FullName, StringComparison.Ordinal));
            if (real is not null) return real;
        }

        // By name: the one type of that name, else a caller's full name, else the declaration of that name
        var named = all.Where(x => string.Equals(x.Type.Name, type.Name, StringComparison.Ordinal)).ToList();
        if (named.Count == 1) return named[0];

        return all.FirstOrDefault(x => string.Equals(x.Type.FullName, type.Name, StringComparison.Ordinal))
               ?? named.FirstOrDefault(x => string.IsNullOrEmpty(x.Type.AssemblyName));
    }

    private IEnumerable<Entry> entries() => _real.Values.Concat(_declared.Values);

    private List<Entry> cards() => resolvedEntries().Where(x => x.Card).ToList();

    /// <summary>
    /// Every type once: a declaration folds into the real type of its name when there is exactly one, so a type
    /// declared on one rung and derived on another is one candidate.
    /// </summary>
    private List<Entry> resolvedEntries()
    {
        var byName = _real.Values.GroupBy(x => x.Type.Name, StringComparer.Ordinal)
            .ToDictionary(x => x.Key, x => x.ToList(), StringComparer.Ordinal);

        var result = new List<Entry>();
        var folded = new Dictionary<Entry, Entry>();
        foreach (var declaration in _declared.Values)
        {
            if (byName.TryGetValue(declaration.Type.Name, out var reals) && reals.Count == 1)
            {
                folded[reals[0]] = combine(folded.GetValueOrDefault(reals[0]) ?? reals[0], declaration);
            }
            else
            {
                result.Add(declaration);
            }
        }

        result.InsertRange(0, _real.Values.Select(x => folded.GetValueOrDefault(x) ?? x));
        return result;
    }

    private static Entry combine(Entry real, Entry declaration)
    {
        var combined = new Entry(real.Type) { Card = real.Card || declaration.Card };
        combined.Labels.UnionWith(real.Labels);
        combined.Labels.UnionWith(declaration.Labels);
        if (string.IsNullOrWhiteSpace(combined.Type.Label) && !string.IsNullOrWhiteSpace(declaration.Type.Label))
        {
            combined.Type = combined.Type with { Label = declaration.Type.Label };
        }

        foreach (var source in new[] { real, declaration })
        {
            foreach (var (member, labels) in source.Fields) labelsOf(combined.Fields, member).UnionWith(labels);
            foreach (var (member, labels) in source.Members) labelsOf(combined.Members, member).UnionWith(labels);
        }

        return combined;
    }

    /// <summary>
    /// The candidates carrying the title as a label: exact matches when there are any, else matches ignoring case, else
    /// matches of the letters and digits alone.
    /// </summary>
    private static List<T> matchLabel<T>(string title, IReadOnlyList<T> candidates, Func<T, HashSet<string>> labels)
    {
        var wanted = normalise(title);
        if (wanted.Length == 0) return [];

        var exact = candidates.Where(x => labels(x).Any(l => string.Equals(normalise(l), wanted, StringComparison.Ordinal))).ToList();
        if (exact.Count > 0) return exact;

        var ignoringCase = candidates.Where(x => labels(x).Any(l => string.Equals(normalise(l), wanted, StringComparison.OrdinalIgnoreCase))).ToList();
        if (ignoringCase.Count > 0) return ignoringCase;

        // A title written as an identifier, as dcb.events and ESDM models name their types: KursDefiniert for "Kurs definiert"
        var key = nameKey(title);
        return key.Length == 0 ? [] : candidates.Where(x => labels(x).Any(l => nameKey(l) == key)).ToList();
    }

    private static void addLabel(HashSet<string> labels, string? label)
    {
        if (!string.IsNullOrWhiteSpace(label)) labels.Add(label.Trim());
    }

    /// <summary>Trimmed, NFC, with every run of white space one space.</summary>
    private static string normalise(string text)
    {
        var normalised = text.Trim().Normalize(NormalizationForm.FormC);
        var builder = new StringBuilder(normalised.Length);
        var space = false;
        foreach (var character in normalised)
        {
            if (char.IsWhiteSpace(character))
            {
                space = true;
                continue;
            }

            if (space && builder.Length > 0) builder.Append(' ');
            space = false;
            builder.Append(character);
        }

        return builder.ToString();
    }

    /// <summary>The letters and digits, upper-cased: <c>Claim reported</c> and <c>ClaimReported</c> share one.</summary>
    private static string nameKey(string text)
    {
        var builder = new StringBuilder(text.Length);
        foreach (var character in text.Normalize(NormalizationForm.FormC))
        {
            if (char.IsLetterOrDigit(character)) builder.Append(char.ToUpperInvariant(character));
        }

        return builder.ToString();
    }
}
