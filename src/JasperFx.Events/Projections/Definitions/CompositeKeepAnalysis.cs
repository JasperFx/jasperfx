using JasperFx.Core.Reflection;
using JasperFx.Events.Aggregation;
using JasperFx.Events.Descriptors;
using JasperFx.Events.Projections.Composite;
using JasperFx.Events.Subscriptions;

namespace JasperFx.Events.Projections.Definitions;

/// <summary>A projection that runs others as its members, whatever its session types are.</summary>
internal interface ICompositeWithMembers
{
    IEnumerable<(int Stage, ISubscriptionSource Source, AsyncOptions Options)> MembersByStage();
}

// marten#5247: the rules behind CompositeKeepReport.
//
// A member that keeps its documents has them as they are at the end of the replay, while the members that are rebuilt go
// through every event again. So a rebuilt member that reads a kept one would read the future, and a kept member that read
// a rebuilt one was built from documents that may come out differently. Members that read each other are therefore kept
// together or not at all, in either direction. Stages say nothing about it: a member can load documents of a later stage.
//
// Reads come from what the member declares and from the types its grouping rules and handlers take. What a member does with
// a session can't be seen. One that is given a session and says nothing could read every other member, so while there is one
// of those, a single rebuilt member takes all of them with it.
internal sealed class CompositeKeepAnalysis
{
    private readonly ISubscriptionSource _source;
    private readonly ProjectionDefinition _before;
    private readonly ProjectionDefinition _after;
    private readonly bool _mixed;
    private readonly Func<ISubscriptionSource, string?>? _whyNot;
    private readonly List<Node> _nodes;
    private readonly List<string> _notes = [];

    public CompositeKeepAnalysis(ISubscriptionSource source, ICompositeWithMembers composite, ProjectionDefinition before,
        bool mixed, Func<ISubscriptionSource, string?>? whyNot)
    {
        _source = source;
        _before = before;
        _after = ProjectionDefinition.For(source);
        _mixed = mixed;
        _whyNot = whyNot;

        _nodes = composite.MembersByStage()
            .Select(x => new Node(x.Stage, x.Source, x.Options,
                _after.Members.First(m => m.Name == x.Source.Name && m.Version == x.Source.Version),
                before.Members.FirstOrDefault(m => m.Name == x.Source.Name)))
            .OrderBy(x => x.Stage).ThenBy(x => x.Name, StringComparer.Ordinal)
            .ToList();
    }

    public CompositeKeepReport Run()
    {
        connect();

        var fromComposite = reasonsOfTheComposite();
        var removed = _before.Members.Where(x => _nodes.All(n => n.Name != x.Name)).ToArray();
        var silent = _nodes.Count > 1 || removed.Length > 0
            ? _nodes.Where(x => x.CouldReadBecause != null).ToArray()
            : [];

        foreach (var node in _nodes)
        {
            node.Reasons.AddRange(fromComposite);
            addOwnReasons(node, removed);

            if (node.Before != null && stageOf(_before, node.Name) is { } stage && stage != node.Stage && node.Links.Count > 0)
            {
                node.Add(CompositeKeepReasonKind.Moved, $"moved from stage {stage} to {node.Stage}");
            }

            node.Rebuilt = node.Reasons.Count > 0;
        }

        followLinks();
        addWhatIsNotSaid(silent, removed);
        addNotes(removed);

        return new CompositeKeepReport(null, null, _source.Name, _before.Version, _source.Version,
            _nodes.Select(x => new CompositeMemberKeepReport(x.Name, x.Stage, x.Reasons.Count == 0, !x.Rebuilt,
                x.Links.Select(l => l.Other.Name).Distinct().OrderBy(n => n, StringComparer.Ordinal).ToArray(),
                silent.Contains(x) ? x.CouldReadBecause : null, x.Reasons)).ToArray(), _notes);
    }

    // ---- Who reads whom ----

    private void connect()
    {
        foreach (var reader in _nodes)
        {
            foreach (var other in _nodes)
            {
                if (ReferenceEquals(reader, other)) continue;

                if (whatItReads(reader, other) is { } what)
                {
                    reader.Links.Add(new Link(other, CompositeKeepReasonKind.Reads, $"reads {what}"));
                    other.Links.Add(new Link(reader, CompositeKeepReasonKind.ReadBy, $"read by {reader.Name}"));
                }
                else if (reader.Documents.Intersect(other.Documents).FirstOrDefault() is { } shared)
                {
                    reader.Links.Add(new Link(other, CompositeKeepReasonKind.SameDocuments,
                        $"writes the same documents as {other.Name} ({shared.ShortNameInCode()})"));
                }
            }
        }
    }

    private static string? whatItReads(Node reader, Node other)
    {
        foreach (var document in other.Documents)
        {
            if (reader.Options.DocumentsRead.Contains(document)) return other.Name;
        }

        if (reader.Aggregation != null && other.Aggregation != null &&
            reader.Aggregation.TakesOutputOf(other.Aggregation) is { } rule)
        {
            return $"{other.Name} ({rule})";
        }

        foreach (var eventType in reader.EventTypes)
        {
            var type = eventType.Closes(typeof(IEvent<>)) && eventType.IsGenericType
                ? eventType.GetGenericArguments()[0]
                : eventType;

            if (!UpstreamTypes.Is(type)) continue;

            // One that isn't about any document in particular, such as IUpdatedEntity, takes what every member hands on
            if (!type.IsGenericType || type.GetGenericArguments().Any(other.Documents.Contains))
            {
                return $"{other.Name} (it handles {type.ShortNameInCode()})";
            }
        }

        return null;
    }

    private void followLinks()
    {
        var queue = new Queue<Node>(_nodes.Where(x => x.Rebuilt));
        while (queue.TryDequeue(out var rebuilt))
        {
            foreach (var member in _nodes)
            {
                if (member.Rebuilt || member.Links.FirstOrDefault(x => ReferenceEquals(x.Other, rebuilt)) is not { } link)
                {
                    continue;
                }

                member.Reasons.Add(new CompositeKeepReason(link.Kind, link.Text, [rebuilt.Name]));
                member.Rebuilt = true;
                queue.Enqueue(member);
            }
        }
    }

    private void addWhatIsNotSaid(IReadOnlyList<Node> silent, IReadOnlyList<ProjectionDefinition> removed)
    {
        if (silent.Count == 0 || (removed.Count == 0 && _nodes.All(x => !x.Rebuilt))) return;

        foreach (var node in _nodes)
        {
            if (silent.Contains(node))
            {
                node.Add(CompositeKeepReasonKind.SaysNothingAboutReads,
                    $"could read other members, because {node.CouldReadBecause}, and doesn't say whether it does");
            }
            else if (!node.Rebuilt)
            {
                var names = silent.Select(x => x.Name).ToArray();
                node.Add(CompositeKeepReasonKind.CouldBeRead,
                    names.Length == 1
                        ? $"could be read by {names[0]}, which doesn't say what it reads"
                        : $"could be read by {string.Join(", ", names)}, which don't say what they read", names);
            }
        }
    }

    // ---- What changed ----

    private List<CompositeKeepReason> reasonsOfTheComposite()
    {
        var reasons = new List<CompositeKeepReason>();

        if (_mixed)
        {
            reasons.Add(new CompositeKeepReason(CompositeKeepReasonKind.Mixed,
                $"the documents of version {_before.Version} are a mix of two definitions", []));
        }

        var comparison = ProjectionDefinitionComparison.Compare(withoutMembers(_before), withoutMembers(_after));
        var changes = comparison.Changes.Where(x => !x.Key.StartsWith(DefinitionKeys.CompositeStage, StringComparison.Ordinal))
            .ToArray();

        if (changes.Length > 0)
        {
            reasons.Add(new CompositeKeepReason(CompositeKeepReasonKind.CompositeChanged,
                $"the composite itself changed: {string.Join(", ", changes.Select(describe))}", []));
        }

        if (whyNotAllCodeIsVisible(comparison) is { } hidden)
        {
            reasons.Add(new CompositeKeepReason(CompositeKeepReasonKind.CodeNotVisible,
                $"not all code of the composite itself can be compared: {hidden}", []));
        }

        if (!_before.Components.ContainsKey(DefinitionKeys.EventTypeFilter) &&
            _after.Components.TryGetValue(DefinitionKeys.EventTypeFilter, out var filter))
        {
            if (filter == DefinitionKeys.EveryEventType)
            {
                _notes.Add($"The definition of version {_before.Version} was recorded before the event types of a composite and the versions of its members were part of it. The report takes it that they were the default.");
            }
            else
            {
                reasons.Add(new CompositeKeepReason(CompositeKeepReasonKind.NotRecorded,
                    $"the composite takes only some event types, and the definition of version {_before.Version} was recorded before that was part of it",
                    []));
            }
        }

        return reasons;

        // At the same version, or the comparison ends with the versions being different
        ProjectionDefinition withoutMembers(ProjectionDefinition x)
            => x.With(_after.Version, DefinitionKeys.IsCodeBesideTheDocuments, members: []);
    }

    private void addOwnReasons(Node node, IReadOnlyList<ProjectionDefinition> removed)
    {
        if (node.Aggregation == null)
        {
            if (node.Source is IAggregateProjection)
            {
                node.Add(CompositeKeepReasonKind.RegisteredWithServices, "is registered with services from the application's container");
            }
            else
            {
                node.Add(CompositeKeepReasonKind.NotAnAggregation, node.Source.Type switch
                {
                    SubscriptionType.CompositeProjection => "is a composite itself",
                    SubscriptionType.FlatTableProjection => "is a flat table projection",
                    _ => "is an event projection"
                });
            }
        }
        else if (_whyNot?.Invoke(node.Source) is { } why)
        {
            node.Add(CompositeKeepReasonKind.NotSupportedByStore, why);
        }

        if (node.Before == null)
        {
            node.Add(CompositeKeepReasonKind.NewMember, $"isn't in version {_before.Version}");
            return;
        }

        addVersionReason(node, node.Before);

        var comparison = ProjectionDefinitionComparison.Compare(asBuilt(node.Before), asBuilt(node.After));
        if (comparison.Changes.Count > 0)
        {
            node.Add(CompositeKeepReasonKind.Changed, $"changed: {string.Join(", ", comparison.Changes.Select(describe))}");
        }

        // What isn't an aggregation is rebuilt anyway
        if (node.Aggregation != null && whyNotAllCodeIsVisible(comparison) is { } hidden)
        {
            node.Add(CompositeKeepReasonKind.CodeNotVisible, $"not all of its code can be compared: {hidden}");
        }

        foreach (var gone in removed)
        {
            if (!readsDocument(node, gone)) continue;
            node.Add(CompositeKeepReasonKind.ReadsRemovedMember, $"reads {gone.Name}, which is no longer a member", gone.Name);
        }

        ProjectionDefinition asBuilt(ProjectionDefinition x) => x.With(node.After.Version, changesNoDocument);
    }

    private static bool changesNoDocument(string key)
        => DefinitionKeys.SaysNothingAboutDocuments(key) || DefinitionKeys.IsCodeBesideTheDocuments(key);

    private static void addVersionReason(Node node, ProjectionDefinition before)
    {
        // A store that gives every member the version of the composite records the member's own version apart
        if (!node.After.Components.TryGetValue(DefinitionKeys.MemberVersion, out var now))
        {
            if (before.Version != node.After.Version)
            {
                node.Add(CompositeKeepReasonKind.VersionChanged,
                    $"has a new version of its own: {before.Version} -> {node.After.Version}");
            }

            return;
        }

        if (before.Components.TryGetValue(DefinitionKeys.MemberVersion, out var then))
        {
            if (then != now) node.Add(CompositeKeepReasonKind.VersionChanged, $"has a new version of its own: {then} -> {now}");
        }
        else if (now != "1")
        {
            node.Add(CompositeKeepReasonKind.NotRecorded,
                $"has version {now} of its own, and the earlier definition was recorded before that was part of it");
        }
    }

    private static string? whyNotAllCodeIsVisible(ProjectionDefinitionComparison comparison)
    {
        // A renamed class, for example. It says so even when both versions have all of their code
        if (comparison.CodeUnknown && comparison.CodeCompared) return string.Join(" ", comparison.Notes);

        if (comparison.CodeCompared && comparison.Before!.Code == ProjectionCodeVisibility.Visible &&
            comparison.After!.Code == ProjectionCodeVisibility.Visible)
        {
            return null;
        }

        if (comparison.Before!.HasCode && comparison.After!.HasCode && comparison.Before.Scheme != comparison.After.Scheme)
        {
            return "the two versions were hashed in different ways";
        }

        var notes = comparison.After!.CodeNotes.Count > 0 ? comparison.After.CodeNotes : comparison.Before.CodeNotes;
        return notes.Count > 0 ? string.Join("; ", notes) : "one of the two versions has no code in it";
    }

    private static bool readsDocument(Node node, ProjectionDefinition gone)
    {
        if (!gone.Components.TryGetValue(DefinitionKeys.Document, out var document)) return false;

        return node.Options.DocumentsRead.Any(x => DefinitionTypeNames.For(x) == document)
               || node.EventTypes.Any(x => UpstreamTypes.Is(x) && x.IsGenericType &&
                                           x.GetGenericArguments().Any(a => DefinitionTypeNames.For(a) == document ||
                                                                           a.IsGenericType && a.GetGenericArguments()
                                                                               .Any(b => DefinitionTypeNames.For(b) == document)));
    }

    private void addNotes(IReadOnlyList<ProjectionDefinition> removed)
    {
        if (removed.Count > 0)
        {
            _notes.Add($"No longer in the composite: {string.Join(", ", removed.Select(x => x.Name))}.");
        }

        foreach (var node in _nodes)
        {
            foreach (var document in node.Options.DocumentsRead)
            {
                var name = DefinitionTypeNames.For(document);
                if (_nodes.Any(x => x.Documents.Contains(document)) ||
                    removed.Any(x => x.Components.TryGetValue(DefinitionKeys.Document, out var d) && d == name))
                {
                    continue;
                }

                _notes.Add($"{node.Name} says that it reads {document.ShortNameInCode()}, and no member of the composite writes that.");
            }
        }
    }

    private static int? stageOf(ProjectionDefinition composite, string member)
    {
        foreach (var (key, names) in composite.Components)
        {
            if (key.StartsWith(DefinitionKeys.CompositeStage, StringComparison.Ordinal) &&
                names.Split(',').Contains(member, StringComparer.Ordinal) &&
                int.TryParse(key.AsSpan(DefinitionKeys.CompositeStage.Length), out var stage))
            {
                return stage;
            }
        }

        return null;
    }

    // "Apply(ReturnReceived)", "document.member:Total added", "the class OrderReturn"
    private static string describe(ComponentChange change)
    {
        var what = change.Key;
        if (DefinitionKeys.IsCode(change.Key))
        {
            var component = DefinitionKeys.CodeComponent(change.Key);
            what = component == "class" ? $"the rest of the class {DefinitionKeys.CodeOwner(change.Key)}" : component;
        }

        return change.Kind switch
        {
            ComponentChangeKind.Added => what + " added",
            ComponentChangeKind.Removed => what + " removed",
            _ when DefinitionKeys.IsCode(change.Key) => what,
            _ => $"{what} {change.Before} -> {change.After}"
        };
    }

    private sealed record Link(Node Other, CompositeKeepReasonKind Kind, string Text);

    private sealed class Node
    {
        public Node(int stage, ISubscriptionSource source, AsyncOptions options, ProjectionDefinition after,
            ProjectionDefinition? before)
        {
            Stage = stage;
            Source = source;
            Options = options;
            After = after;
            Before = before;
            Aggregation = source as ICompositeMember;
            Documents = Aggregation != null
                ? [Aggregation.DocumentType]
                : (source as IPublishesTypes)?.PublishedTypes().ToArray() ?? [];
            EventTypes = source switch
            {
                IAggregateProjection aggregate => aggregate.AllEventTypes,
                EventFilterable filterable => filterable.IncludedEventTypes.ToArray(),
                _ => []
            };
            CouldReadBecause = howItCouldRead();
        }

        public int Stage { get; }
        public ISubscriptionSource Source { get; }
        public string Name => Source.Name;
        public AsyncOptions Options { get; }
        public ProjectionDefinition After { get; }
        public ProjectionDefinition? Before { get; }
        public ICompositeMember? Aggregation { get; }
        public IReadOnlyList<Type> Documents { get; }
        public IReadOnlyList<Type> EventTypes { get; }
        public string? CouldReadBecause { get; }
        public List<Link> Links { get; } = [];
        public List<CompositeKeepReason> Reasons { get; } = [];

        // For a reason that stays whatever the silent members say about their reads
        public bool Rebuilt { get; set; }

        public void Add(CompositeKeepReasonKind kind, string text, params string[] members)
            => Reasons.Add(new CompositeKeepReason(kind, text, members));

        private string? howItCouldRead()
        {
            // Its members read, and what they say is about their own composite
            if (Source.Type == SubscriptionType.CompositeProjection) return "it is a composite itself";
            if (Options.SaysWhatItReads) return null;
            if (Aggregation != null) return Aggregation.CanLoadDocuments();

            // Columns from event members. There is no code that is given a session
            if (Source.Type == SubscriptionType.FlatTableProjection) return null;

            return Source is IAggregateProjection
                ? "it is registered with services from the application's container"
                : "an event projection is given a session";
        }
    }
}
