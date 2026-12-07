using JasperFx.Descriptors;

namespace JasperFx.Events.EventModeling;

/// <summary>
/// One label per type across an assembled Event Model (D6, D7 of the labels design): collects every label the
/// sources carry, settles two different labels for one type, and stamps the winner on every copy of the type, so
/// a card from a source that sent no label shows the label the model knows.
/// </summary>
/// <remarks>
/// <para>
/// Types are matched the way <see cref="EventModelSliceDescriptor.SameType"/> matches them: a real type by its
/// full name, a declaration (no assembly) by its name. A declaration and a real type meet only when exactly one
/// real type in the model has that name; with two, a declaration by that name could mean either and takes neither
/// label.
/// </para>
/// <para>
/// Two different labels for a real type: every source reads them from the type's attribute, so one of the sources
/// is out of date, and its rung says nothing about which. The first label collected wins, so the caller decides by
/// the order it collects in (the label order of <see cref="EventModelDescriptor.MergeWithLabelOrder"/>).
/// A label declared by name carries no attribute: it is somebody's choice, so a declared label wins, otherwise the
/// higher rung, and a tie keeps the first (<see cref="EventModelLabels.WinsOver"/>). Each loser is recorded as a
/// <see cref="HotspotOrigin.SourceDisagreement"/> about the type's label, which <see cref="PlaceDisagreements"/> puts
/// on the slices that hold the type.
/// </para>
/// </remarks>
internal sealed class EventModelLabelIndex : IEventModelTypeVisitor
{
    private sealed record Entry(string Label, EventModelProvenance Rung);

    // A loser, with the type it is about: a real type by full name, a declaration by name
    private sealed record Disagreement(bool Real, string Id, HotspotDescriptor Hotspot);

    private readonly Dictionary<string, Entry> _real = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Entry> _declared = new(StringComparer.Ordinal);

    // Every real type seen by its simple name, labelled or not, to tell whether a declaration by name is ambiguous
    private readonly Dictionary<string, HashSet<string>> _realNames = new(StringComparer.Ordinal);

    private readonly List<Disagreement> _disagreements = new();
    private readonly HashSet<string> _disagreementKeys = new(StringComparer.Ordinal);
    private bool _resolved;

    /// <summary>No source carried a label: stamping would change nothing.</summary>
    public bool IsEmpty => _real.Count == 0 && _declared.Count == 0;

    /// <summary>The labels that lost to another label for the same type.</summary>
    public IReadOnlyList<HotspotDescriptor> Disagreements
    {
        get
        {
            resolve();
            return _disagreements.Select(x => x.Hotspot).ToList();
        }
    }

    /// <summary>
    /// Put each disagreement on every slice in <paramref name="slices"/> that holds its type, where a canvas draws it
    /// beside the label it is about, and return the ones no slice holds: those belong to the model.
    /// </summary>
    public IReadOnlyList<HotspotDescriptor> PlaceDisagreements(IList<EventModelSliceDescriptor> slices)
    {
        resolve();
        var unplaced = new List<HotspotDescriptor>();

        foreach (var disagreement in _disagreements)
        {
            var key = keyOf(disagreement);
            var placed = false;

            for (var i = 0; i < slices.Count; i++)
            {
                var slice = slices[i];
                if (!holds(slice, key)) continue;

                placed = true;
                var hotspot = disagreement.Hotspot;
                if (slice.Hotspots.Any(x => x.Origin == hotspot.Origin && x.Text == hotspot.Text)) continue;

                slices[i] = slice with { Hotspots = slice.Hotspots.Append(hotspot).ToList() };
            }

            if (!placed) unplaced.Add(disagreement.Hotspot);
        }

        return unplaced;
    }

    /// <summary>Collect every type <paramref name="model"/> holds.</summary>
    public void Collect(EventModelDescriptor model)
    {
        var self = this;
        EventModelTypeMap.Walk(model, ref self);
    }

    /// <summary>Collect every type <paramref name="slice"/> holds.</summary>
    public void Collect(EventModelSliceDescriptor slice)
    {
        var self = this;
        EventModelTypeMap.Walk(slice, ref self);
    }

    void IEventModelTypeVisitor.Visit(TypeDescriptor type, EventModelProvenance rung) => observe(type, rung);

    /// <summary>The model with the winning label on every copy of each labelled type, or the model itself when there are none.</summary>
    public EventModelDescriptor Stamp(EventModelDescriptor model)
    {
        if (IsEmpty) return model;
        resolve();
        return EventModelTypeMap.Map(model, (type, _) => stamp(type));
    }

    /// <summary>The slice with the winning label on every copy of each labelled type, or the slice itself when there are none.</summary>
    public EventModelSliceDescriptor Stamp(EventModelSliceDescriptor slice)
    {
        if (IsEmpty) return slice;
        resolve();
        return EventModelTypeMap.Map(slice, (type, _) => stamp(type));
    }

    /// <summary>
    /// <paramref name="merged"/> with the labels of the two slices it was merged from, so a label survives the merge
    /// whichever side won the role it sits in. Disagreements are not recorded here: the model merge records them.
    /// </summary>
    public static EventModelSliceDescriptor Carry(EventModelSliceDescriptor merged, EventModelSliceDescriptor first,
        EventModelSliceDescriptor second)
    {
        // Most merges carry no label at all: settle that without building an index (jasperfx#1367)
        if (!HasLabel(first) && !HasLabel(second)) return merged;

        var index = new EventModelLabelIndex();
        index.Collect(first);
        index.Collect(second);
        return index.Stamp(merged);
    }

    /// <summary>Whether any type <paramref name="slice"/> holds carries a label. Allocates nothing.</summary>
    public static bool HasLabel(EventModelSliceDescriptor slice)
    {
        var finder = new LabelFinder();
        EventModelTypeMap.Walk(slice, ref finder);
        return finder.Found;
    }

    /// <summary>The label of <paramref name="type"/> in this model, or null when it has none.</summary>
    public string? LabelOf(TypeDescriptor type)
    {
        resolve();

        if (!isDeclaration(type))
        {
            return _real.TryGetValue(type.FullName, out var real) ? real.Label : null;
        }

        if (_declared.TryGetValue(type.Name, out var declared)) return declared.Label;

        return onlyRealTypeNamed(type.Name) is { } fullName && _real.TryGetValue(fullName, out var only)
            ? only.Label
            : null;
    }

    private void observe(TypeDescriptor type, EventModelProvenance rung)
    {
        // A new real type can make a name ambiguous, so resolution starts over
        _resolved = false;

        if (!isDeclaration(type))
        {
            if (!_realNames.TryGetValue(type.Name, out var fullNames))
            {
                _realNames[type.Name] = fullNames = new HashSet<string>(StringComparer.Ordinal);
            }

            fullNames.Add(type.FullName);
        }

        if (string.IsNullOrWhiteSpace(type.Label)) return;

        var label = type.Label.Trim();
        if (isDeclaration(type)) add(_declared, real: false, type.Name, type.Name, label, rung);
        else add(_real, real: true, type.FullName, type.Name, label, rung);
    }

    private void add(Dictionary<string, Entry> entries, bool real, string key, string name, string label,
        EventModelProvenance rung)
    {
        var candidate = new Entry(label, rung);
        entries[key] = entries.TryGetValue(key, out var current)
            ? settle(name, current, candidate, byRung: !real, real, key)
            : candidate;
    }

    // Two labels for one type: the one that wins, with the loser recorded when the texts differ. A real type's
    // labels all come from its attribute, so they settle by order (the first stays); a declared label by rung.
    private Entry settle(string name, Entry current, Entry candidate, bool byRung, bool real, string id)
    {
        var candidateWins = byRung && EventModelLabels.WinsOver(candidate.Rung, current.Rung);

        if (string.Equals(current.Label, candidate.Label, StringComparison.Ordinal))
        {
            // Agreement: keep the entry that would win, so a later third label is weighed against it
            return candidateWins ? candidate : current;
        }

        var (winner, loser) = candidateWins ? (candidate, current) : (current, candidate);
        disagree(name, winner, loser, real, id);
        return winner;
    }

    // One disagreement per type and pair of labels: a source can hold the type at several rungs, which would
    // otherwise word the same conflict twice
    private void disagree(string name, Entry winner, Entry loser, bool real, string id)
    {
        if (!_disagreementKeys.Add($"{(real ? "T" : "N")}:{id}\u0000{winner.Label}\u0000{loser.Label}")) return;
        _disagreements.Add(new Disagreement(real, id, HotspotDescriptor.LabelDisagreement(name, claim(winner), claim(loser))));
    }

    // One key per type as the canvas shows it: a real type by full name, and a declaration that meets exactly one
    // real type is that type; any other declaration by name
    private (bool Real, string Id) keyOf(TypeDescriptor type)
        => !isDeclaration(type) ? (true, type.FullName)
            : onlyRealTypeNamed(type.Name) is { } fullName ? (true, fullName) : (false, type.Name);

    private (bool Real, string Id) keyOf(Disagreement disagreement)
        => disagreement.Real ? (true, disagreement.Id)
            : onlyRealTypeNamed(disagreement.Id) is { } fullName ? (true, fullName) : (false, disagreement.Id);

    private bool holds(EventModelSliceDescriptor slice, (bool Real, string Id) key)
    {
        var finder = new TypeFinder(this, key);
        EventModelTypeMap.Walk(slice, ref finder);
        return finder.Found;
    }

    // Whether a slice holds the type of a key; a struct, so the walk allocates nothing
    private struct TypeFinder(EventModelLabelIndex index, (bool Real, string Id) key) : IEventModelTypeVisitor
    {
        public bool Found { get; private set; }

        public void Visit(TypeDescriptor type, EventModelProvenance rung)
        {
            if (Found) return;

            var (real, id) = index.keyOf(type);
            if (real == key.Real && string.Equals(id, key.Id, StringComparison.Ordinal)) Found = true;
        }
    }

    // Whether any type carries a label
    private struct LabelFinder : IEventModelTypeVisitor
    {
        public bool Found { get; private set; }

        public void Visit(TypeDescriptor type, EventModelProvenance rung)
        {
            if (!Found && !string.IsNullOrWhiteSpace(type.Label)) Found = true;
        }
    }

    private static EventModelClaim claim(Entry entry) => new(entry.Rung, EventModelLabels.Quoted(entry.Label));

    // A declaration meets the one real type of its name, if there is exactly one
    private void resolve()
    {
        if (_resolved) return;
        _resolved = true;

        foreach (var (name, declared) in _declared)
        {
            if (onlyRealTypeNamed(name) is not { } fullName) continue;

            // A label declared by name is somebody's choice: it meets the real type's label by rung
            _real[fullName] = _real.TryGetValue(fullName, out var real)
                ? settle(name, real, declared, byRung: true, real: true, fullName)
                : declared;
        }
    }

    private string? onlyRealTypeNamed(string name)
    {
        if (!_realNames.TryGetValue(name, out var fullNames) || fullNames.Count != 1) return null;

        // The set's own struct enumerator: First() would box one
        foreach (var fullName in fullNames) return fullName;
        return null;
    }

    private TypeDescriptor stamp(TypeDescriptor type)
    {
        var label = LabelOf(type);
        return string.Equals(label, type.Label, StringComparison.Ordinal) ? type : type with { Label = label };
    }

    private static bool isDeclaration(TypeDescriptor type) => string.IsNullOrEmpty(type.AssemblyName);
}
