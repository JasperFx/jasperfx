using System.Text.Json.Serialization;

namespace JasperFx.Events.EventModeling;

/// <summary>
/// Where a hotspot came from.
/// </summary>
public enum HotspotOrigin
{
    /// <summary>
    /// A specification bound to the slice is pending — it cannot pass yet, or has no bound
    /// steps. The primary hotspot mechanism (jasperfx#689): an open question in a spec-driven
    /// flow <em>is</em> a pending spec, so the hotspot comes from the spec, not from a builder call.
    /// </summary>
    PendingSpecification,

    /// <summary>
    /// Free-text prose declared through the overlay with <c>Hotspot("…")</c> on a slice or on the
    /// model (jasperfx#690) — the open question that has no specification behind it yet. Sources
    /// may emit it too.
    /// </summary>
    Prose,

    /// <summary>
    /// Two sources describing the same slice made different claims about the same role, and
    /// <see cref="EventModelSliceDescriptor.Merge"/> had to drop one of them (jasperfx#704).
    /// </summary>
    /// <remarks>
    /// <para>
    /// <em>The code says this slice emits <c>OrderPlaced</c>; production says it appends
    /// <c>OrderPlaced</c> <b>and</b> <c>AuditRecorded</c></em> is arguably the most valuable thing a
    /// four-source model can tell you, and a first-wins merge destroyed exactly that signal — the
    /// losing claim vanished with no trace. This origin records it instead.
    /// </para>
    /// <para>
    /// Emitted by <see cref="EventModelSliceDescriptor.Merge"/> rather than by any source, and only
    /// when a claim is actually lost. Two sources on the same rung whose lists simply union have not
    /// disagreed about anything, so nothing is recorded — a model with no disagreements is identical
    /// to one produced before jasperfx#704.
    /// </para>
    /// </remarks>
    SourceDisagreement,

    /// <summary>
    /// Several of a service's Event Models were folded into one because the consumer's wire carries
    /// only a single <see cref="EventModelDescriptor"/> (jasperfx#837). Emitted by
    /// <see cref="EventModelSetDescriptor.Collapse"/>.
    /// </summary>
    /// <remarks>
    /// Distinct from <see cref="SourceDisagreement"/>, which is two sources describing one slice
    /// differently. Nothing here disagreed: the models were about different things, and one of them
    /// lost its <em>name</em> along with the boundary that name stood for. Appended rather than
    /// slotted in, because <see cref="HotspotOrigin"/> goes over the wire as an integer under the
    /// System.Text.Json defaults.
    /// </remarks>
    ModelCollapse,

    /// <summary>
    /// One source described two <em>different</em> slices under the same name — two different handler
    /// types — so <see cref="EventModelSliceDescriptor.Merge"/> kept the first and refused to fold the
    /// second into it (jasperfx#954).
    /// </summary>
    /// <remarks>
    /// <para>
    /// Folding them was the bug: the survivor took the first handler while the role lists unioned, so
    /// the model attributed the second handler's output to the first and recorded nothing. Wolverine's
    /// <c>MultipleHandlerBehavior.Separated</c> is how it happens in practice — one message, one handler
    /// per module, every slice named for the message (JasperFx/wolverine#4829).
    /// </para>
    /// <para>
    /// Distinct from <see cref="SourceDisagreement"/>, which is two sources describing <em>one</em>
    /// slice differently. Here nothing disagreed about a slice; two slices shared a key. Appended rather
    /// than slotted in, because <see cref="HotspotOrigin"/> goes over the wire as an integer under the
    /// System.Text.Json defaults.
    /// </para>
    /// </remarks>
    SliceCollision,

    /// <summary>
    /// A specification's command is handled by several slices and nothing in its binding — a domain, a
    /// namespace, an explicit slice — picks one, so <see cref="EventModelSpecifications.Link"/> linked it to
    /// none of them rather than guess (jasperfx#995). Also raised when an explicit slice marker names a
    /// slice the model does not have. Appended for the same wire reason as <see cref="SliceCollision"/>.
    /// </summary>
    UnresolvedSpecification,

    /// <summary>
    /// A slice carries a role its <see cref="SlicePattern"/> rules out — a
    /// <see cref="SlicePattern.Query"/> that appends events, starts a stream or sends a command
    /// (jasperfx#1003). <see cref="HotspotDescriptor.Role"/> names the offending role.
    /// </summary>
    /// <remarks>
    /// Computed from the slice's roles on every read, like <see cref="EventModelSliceDescriptor.Elements"/>,
    /// and exposed on <see cref="EventModelSliceDescriptor.PatternViolations"/> rather than stored in
    /// <see cref="EventModelSliceDescriptor.Hotspots"/>, so it disappears the moment the code or the model
    /// is fixed. Appended for the same wire reason as <see cref="SliceCollision"/>.
    /// </remarks>
    PatternViolation,

    /// <summary>
    /// A specification refuses a command for a reason the slice does not declare (jasperfx#1297). The
    /// <see cref="EventModelProvenance.Specified"/> rung brought a rejection reason that the slice's declared
    /// <see cref="EventModelSliceDescriptor.RejectionReasons"/> lack — like a spec whose command no slice handles,
    /// it is the model not knowing something the specs do. <see cref="HotspotDescriptor.Text"/> names the reason
    /// and the <c>Refuses("…")</c> that would declare it.
    /// </summary>
    /// <remarks>
    /// Raised by <see cref="EventModelSliceDescriptor.Merge"/> when the declared list is non-empty and lacks the
    /// reason, and by a spec source (Bobcat) that can name the specification. Never raised against the
    /// <see cref="EventModelProvenance.Derived"/> rung, which does not read method bodies and so never claims
    /// rejection reasons. Appended for the same wire reason as <see cref="SliceCollision"/>.
    /// </remarks>
    UndeclaredRejection,

    /// <summary>
    /// A field of a view or an emitted event comes from nowhere the model can see (jasperfx#1299): a view field that
    /// matches no field of an event the view consumes or a read model it reads, by name or mapping, or an
    /// emitted-event field that comes from none of the slice's sources (the command, an aggregate or decider model,
    /// a consumed event, a read model it reads) and is not a <c>[Generated]</c> value. Graded as a question, like
    /// <see cref="Prose"/>, never as a disagreement.
    /// </summary>
    /// <remarks>
    /// Computed on <see cref="EventModelDescriptor.IncompleteInformation"/> from the merged slices and shapes on
    /// every read, like <see cref="EventModelSliceDescriptor.PatternViolations"/>, and raised only for a slice that
    /// has a <see cref="EventModelProvenance.Declared"/> or <see cref="EventModelProvenance.Specified"/> rung — a
    /// purely derived model gets none. <see cref="HotspotDescriptor.SliceName"/> and
    /// <see cref="HotspotDescriptor.Field"/> are the structured form. Appended for the same wire reason as
    /// <see cref="SliceCollision"/>.
    /// </remarks>
    IncompleteInformation,

    /// <summary>
    /// A specification claims a rule the slice does not declare (jasperfx#1307): its
    /// <see cref="SpecificationDescriptor.ClaimedRule"/> matches none of the slice's
    /// <see cref="EventModelSliceDescriptor.Rules"/> by text. Like <see cref="UndeclaredRejection"/>, it is the model
    /// not knowing something the specs do — and, because rules join by text, it is also how a misspelt claim shows
    /// up. <see cref="HotspotDescriptor.Text"/> names the rule and the <c>Rule("…")</c> that would declare it.
    /// </summary>
    /// <remarks>
    /// Computed on <see cref="EventModelSliceDescriptor.RuleHotspots"/> from the slice's rules and specifications on
    /// every read, like <see cref="EventModelSliceDescriptor.PatternViolations"/>, so it goes away when the rule is
    /// declared or the claim corrected. Raised only against a slice that declares at least one rule, as
    /// <see cref="UndeclaredRejection"/> is raised only against a non-empty declared list: a model that declares no
    /// rules has said nothing a claim could contradict. Appended for the same wire reason as
    /// <see cref="SliceCollision"/>.
    /// </remarks>
    UndeclaredRule,

    /// <summary>
    /// A slice declares a rule that no bound specification claims (jasperfx#1307) — a rule with no example under
    /// it, which in Example Mapping is a rule nobody has finished thinking about.
    /// <see cref="HotspotDescriptor.Text"/> names the rule.
    /// </summary>
    /// <remarks>
    /// Computed on <see cref="EventModelSliceDescriptor.RuleHotspots"/> on every read, so it retires itself the
    /// moment a specification claims the rule. Whether the claiming specifications pass is run evidence and not
    /// this hotspot's business. Appended for the same wire reason as <see cref="SliceCollision"/>.
    /// </remarks>
    UnclaimedRule,

    /// <summary>
    /// A hint on a slice is marked as a guess (jasperfx#1308): its author, usually a board import, wrote
    /// <c>Inferred()</c> after it, and nobody has decided it since. <see cref="HotspotDescriptor.Role"/> names the
    /// role the hint fills and <see cref="HotspotDescriptor.Text"/> the hint, and whether a higher rung now agrees
    /// with it or says otherwise.
    /// </summary>
    /// <remarks>
    /// Computed on <see cref="EventModelSliceDescriptor.InferredHintHotspots"/> from the slice's
    /// <see cref="EventModelSliceDescriptor.InferredHints"/> on every read, and drawn as a
    /// <see cref="EventModelElementKind.Hotspot"/> element like a <see cref="PatternViolation"/>. One per marker,
    /// for as long as the marker is there: code that agrees with a guess does not clear it, because in a
    /// definition-first flow the code was written from the guess. Appended for the same wire reason as
    /// <see cref="SliceCollision"/>.
    /// </remarks>
    InferredHint,
}

/// <summary>
/// One source's claim about one role, as it stood before a merge resolved the disagreement
/// (jasperfx#704).
/// </summary>
/// <param name="Provenance">
///     The rung the claim came from. A rung, not an identity: several sources legitimately sit on one
///     (jasperfx#859).
/// </param>
/// <param name="Value">
///     Display rendering of what was claimed: short type names for the typed roles, the value itself
///     for the scalar ones.
/// </param>
/// <param name="Source">
///     <em>Which</em> source claimed it — the contributing slice's
///     <see cref="EventModelSliceDescriptor.Origin"/>, rendered. Null when the source did not
///     attribute itself (jasperfx#859).
/// </param>
// jasperfx#859 / 2.73.1. [method: JsonConstructor] is not decoration: the moment this type has a
// SECOND parameterized constructor, System.Text.Json refuses to deserialize it at all --
// "Deserialization of types without a parameterless constructor, a singular parameterized
// constructor, or a parameterized constructor annotated with 'JsonConstructorAttribute' is not
// supported" -- and every descriptor carrying a SourceDisagreement fails on the way back in off the
// wire. SpecificationDescriptor in this same folder has the identical pairing for the same reason.
[method: JsonConstructor]
public sealed record EventModelClaim(EventModelProvenance Provenance, string Value, string? Source = null)
{
    /// <summary>
    /// A claim from a source that did not attribute itself — the 2.72.0 shape, kept as its own
    /// constructor rather than left to <see cref="Source"/>'s default.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Binary compatibility. A defaulted parameter on a record's primary constructor is a
    /// <em>source</em>-compatible addition and a <em>binary</em>-breaking one: the compiler emits a
    /// single three-argument constructor, so the two-argument signature 2.72.0 published stopped
    /// existing and an assembly compiled against it threw <c>MissingMethodException</c> rather than
    /// picking up the default. This restores that signature (jasperfx#859, 2.73.1).
    /// </para>
    /// <para>
    /// ⚠ <c>Deconstruct</c> is deliberately <em>not</em> restored alongside it. Its arity changed the
    /// same way, but a two-output overload would silently drop <see cref="Source"/> for anyone
    /// destructuring a claim in new code — the one thing jasperfx#859 exists to stop losing. Nothing
    /// in the Critter Stack deconstructs a claim; recompile if you do.
    /// </para>
    /// </remarks>
    public EventModelClaim(EventModelProvenance provenance, string value)
        : this(provenance, value, null)
    {
    }

    /// <summary>
    /// Who made this claim, for display: the source when it attributed itself, else the rung
    /// (jasperfx#859).
    /// </summary>
    /// <remarks>
    /// <para>
    /// <see cref="Provenance"/> alone is not an identity. Spec-first work has a declared model file
    /// <em>and</em> specs, and both are <see cref="EventModelProvenance.Declared"/> by construction;
    /// add production observation and several sources can share
    /// <see cref="EventModelProvenance.Observed"/> too. So a disagreement rendered from the rung
    /// alone reads as <c>Declared claims Automation; Declared claims Command</c> — one source
    /// apparently contradicting itself, with nothing to identify either party.
    /// </para>
    /// <para>
    /// A source names itself by stamping <see cref="EventModelSliceDescriptor.Origin"/> on the slices
    /// it contributes — a file path, a suite or assembly name, a store URI, whatever it can supply.
    /// </para>
    /// <para>
    /// ⚠ As accurate as that member is. <see cref="EventModelSliceDescriptor.Origin"/> is one scalar
    /// per slice and merges like any other role, so on a slice already folded from several attributed
    /// sources it is the origin that <em>survived</em> — the same summary-versus-per-role gap
    /// <see cref="EventModelSliceDescriptor.Provenance"/> has against
    /// <see cref="EventModelSliceDescriptor.ClaimedBy"/>. A claimant therefore always names a source
    /// that really did contribute to the slice, and for the two-source merge this exists for it names
    /// the one that made the claim.
    /// </para>
    /// </remarks>
    public string Claimant => Source ?? Provenance.ToString();
}

/// <summary>
/// A hotspot — an open question, a conflict, or (primarily) a specification that is still
/// pending. Attached to a slice, where it renders in the canonical hotspot colour in the
/// wireframe lane, or to the whole model when the question is not about one slice
/// (jasperfx#687 decision 6, jasperfx#689, jasperfx#690).
/// </summary>
/// <param name="Origin">Whether this hotspot is a pending specification or prose.</param>
/// <param name="Text">
///     Display text. For a pending specification this is the spec identity
///     (<c>{Feature}/{Scenario}</c>); for prose it is the note itself.
/// </param>
/// <param name="SpecificationIdentity">
///     The <c>{Feature}/{Scenario}</c> identity of the specification, when <see cref="Origin"/> is
///     <see cref="HotspotOrigin.PendingSpecification"/> or <see cref="HotspotOrigin.UnresolvedSpecification"/>;
///     otherwise null.
/// </param>
public sealed record HotspotDescriptor(
    HotspotOrigin Origin,
    string Text,
    string? SpecificationIdentity = null)
{
    /// <summary>
    /// The role two sources disagreed about, when <see cref="Origin"/> is
    /// <see cref="HotspotOrigin.SourceDisagreement"/>; otherwise null (jasperfx#704).
    /// </summary>
    /// <remarks>
    /// Also null on a disagreement about a type's Event Model label (<see cref="LabelDisagreement"/>): a label is
    /// the type's wherever it appears, not one role's.
    /// </remarks>
    [JsonConverter(typeof(TolerantHotspotRoleConverter))] // jasperfx#1429: a role this build does not know reads as null
    public EventModelRole? Role { get; init; }

    /// <summary>
    /// The claim the merge kept, when <see cref="Origin"/> is
    /// <see cref="HotspotOrigin.SourceDisagreement"/>; otherwise null (jasperfx#704).
    /// </summary>
    /// <remarks>
    /// <see cref="Text"/> already renders the same information for a viewer that only knows how to
    /// draw a hotspot. This and <see cref="LosingClaim"/> are the structured form, for a reader that
    /// wants to act on it — decide which source to trust and which to fix.
    /// </remarks>
    public EventModelClaim? WinningClaim { get; init; }

    /// <summary>
    /// The claim the merge dropped, when <see cref="Origin"/> is
    /// <see cref="HotspotOrigin.SourceDisagreement"/>; otherwise null (jasperfx#704).
    /// </summary>
    /// <remarks>
    /// <para>
    /// A pair rather than a list because merges are pairwise: three sources disagreeing about one
    /// role produce two of these, each naming the two claims that actually met.
    /// </para>
    /// <para>
    /// This doc previously added that keeping the pair to two scalars is what keeps
    /// <see cref="HotspotDescriptor"/>'s record equality value-based, "which the merge's own
    /// de-duplication relies on". Neither half of that holds: the merge de-duplicates on
    /// <see cref="Origin"/> + <see cref="Text"/> as a string key, never on equality, and equality is
    /// hand-written at the bottom of this type anyway — it has to be, because
    /// <see cref="CollapsedModelNames"/> is a collection and a record compares one by reference
    /// (jasperfx#853). So the shape of a claim is free to change; adding a <em>member</em> to this
    /// type is what carries an obligation, and it is recorded there.
    /// </para>
    /// </remarks>
    public EventModelClaim? LosingClaim { get; init; }

    /// <summary>
    /// The service whose Event Models were folded, when <see cref="Origin"/> is
    /// <see cref="HotspotOrigin.ModelCollapse"/>; otherwise null (jasperfx#853).
    /// </summary>
    public string? ServiceName { get; init; }

    /// <summary>
    /// Every model that went into the fold, in order, when <see cref="Origin"/> is
    /// <see cref="HotspotOrigin.ModelCollapse"/>; otherwise empty (jasperfx#853).
    /// </summary>
    /// <remarks>
    /// The same rule <see cref="WinningClaim"/> states: <see cref="Text"/> renders this for a viewer
    /// that only knows how to draw a hotspot, and this is the structured form for a reader that wants
    /// to <em>act</em> on it — offer a picker, route per model, count them. Without it a consumer has
    /// to pull identifiers back out of a formatted sentence, which is the shape
    /// <see cref="SourceDisagreement"/> was given <see cref="WinningClaim"/> to avoid.
    /// </remarks>
    public IReadOnlyList<string> CollapsedModelNames { get; init; } = Array.Empty<string>();

    /// <summary>
    /// The slice a model-level computed hotspot is about, when <see cref="Origin"/> is
    /// <see cref="HotspotOrigin.IncompleteInformation"/>; otherwise null (jasperfx#1299). A hotspot stored on a
    /// slice has no need of it; one computed on the model has nowhere else to say which slice it means. The
    /// computed rule hotspots (<see cref="HotspotOrigin.UndeclaredRule"/>, <see cref="HotspotOrigin.UnclaimedRule"/>,
    /// jasperfx#1307) carry it too, so they can be gathered across a model.
    /// </summary>
    public string? SliceName { get; init; }

    /// <summary>
    /// The field the hotspot is about as <c>{Type}.{Field}</c>, when <see cref="Origin"/> is
    /// <see cref="HotspotOrigin.IncompleteInformation"/>; otherwise null (jasperfx#1299). The structured form a
    /// viewer marks the field with, so nothing is parsed back out of <see cref="Text"/>.
    /// </summary>
    public string? Field { get; init; }

    /// <summary>
    /// The rule the hotspot is about, when <see cref="Origin"/> is <see cref="HotspotOrigin.UndeclaredRule"/> or
    /// <see cref="HotspotOrigin.UnclaimedRule"/>; otherwise null (jasperfx#1307). The structured form a viewer
    /// marks the rule with, as <see cref="Field"/> is for a field, so nothing is parsed back out of
    /// <see cref="Text"/>.
    /// </summary>
    public string? Rule { get; init; }

    /// <summary>
    /// Whether this <see cref="HotspotOrigin.Prose"/> hotspot is an Example Mapping question — the red card, asked
    /// on a slice with <c>Question("…")</c> (jasperfx#1307). False for every other hotspot.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A marker on the prose hotspot rather than an origin of its own. <see cref="HotspotOrigin.Prose"/> already
    /// means "the open question that has no specification behind it yet", so a question is that hotspot said in
    /// Example Mapping's vocabulary, not a second kind of thing; and a consumer that predates this member reads
    /// the origin it has always known and draws the sticky it has always drawn, where an origin it has no name
    /// for fails to read at all on a wire that writes enums as strings.
    /// </para>
    /// <para>
    /// What the marker adds is that a viewer can draw the card as a question and count a slice's questions apart
    /// from its other notes (<see cref="ExampleMapDescriptor.Questions"/>).
    /// </para>
    /// <para>
    /// A note and a question with the same text are one hotspot to a merge, which keys on origin and text: the
    /// first one in is kept.
    /// </para>
    /// </remarks>
    public bool IsQuestion { get; init; }

    /// <summary>
    /// The message type a delivery hotspot is about, by name, when the hotspot is a
    /// <see cref="DeliveryDisagreement"/>, an <see cref="OrderingDisagreement"/> or the
    /// <see cref="UndeclaredDelivery"/> question; otherwise null (jasperfx#1438). Not written when null, so every
    /// other hotspot goes on the wire as before.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? MessageType { get; init; }

    /// <summary>
    /// Which declaration of <see cref="MessageType"/> a <see cref="HotspotOrigin.SourceDisagreement"/> is about — its
    /// delivery guarantee or its ordering — when it is a <see cref="DeliveryDisagreement"/> or an
    /// <see cref="OrderingDisagreement"/>; otherwise null (jasperfx#1438).
    /// </summary>
    /// <remarks>
    /// A marker on a disagreement rather than an origin or a role of its own, for the reason <see cref="IsQuestion"/>
    /// is one: a reader that predates it reads the origin it has always known, skips a member it has never heard of,
    /// and draws the disagreement it has always drawn, where an origin or a role it has no name for would fail to
    /// read on a wire that writes enums as strings. Not written when null.
    /// </remarks>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public MessageDisagreement? MessageDisagreement { get; init; }

    /// <summary>
    /// The model or projection a <see cref="BoundaryDisagreement"/> is about, by name: the type a command slice reads
    /// by tag, whose declared event types and the events the code reads through it differ (jasperfx#1445). Null on
    /// every other hotspot, and then not written, so every other hotspot goes on the wire as before.
    /// </summary>
    /// <remarks>
    /// A marker on a <see cref="HotspotOrigin.SourceDisagreement"/> for the reason <see cref="MessageDisagreement"/>
    /// is one: it tells a boundary disagreement apart from a disagreement about which reads the slice has, which also
    /// carries <see cref="EventModelRole.Reads"/>, without an origin an older reader has no name for.
    /// </remarks>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? BoundaryReadType { get; init; }

    /// <summary>
    /// A message type's declared <see cref="DeliveryGuarantee"/> that the configuration, as built, does not deliver, or
    /// two declarations of it that differ (jasperfx#1438): a <see cref="HotspotOrigin.SourceDisagreement"/> marked
    /// <see cref="Events.EventModeling.MessageDisagreement.Delivery"/>.
    /// </summary>
    /// <remarks>
    /// Against the configuration, <paramref name="winner"/> is the inferred value with the endpoint behind it, which is what runs, and
    /// <paramref name="loser"/> the declaration; <see cref="MessageDeliveryDescriptor.Disagreements"/> raises it that
    /// way. A derived source may raise it itself. It has no <see cref="Role"/>: a declaration about a message type
    /// is the type's, not one slice role's.
    /// </remarks>
    /// <param name="messageType">The message type's name.</param>
    /// <param name="winner">The claim that stands: the value inferred from the configuration, or the declaration a merge kept.</param>
    /// <param name="loser">The claim it contradicts: the declaration, or the declaration a merge dropped.</param>
    /// <param name="text">The text to show; by default the two claims, as every disagreement renders them.</param>
    public static HotspotDescriptor DeliveryDisagreement(string messageType, EventModelClaim winner,
        EventModelClaim loser, string? text = null)
        => messageDisagreement(Events.EventModeling.MessageDisagreement.Delivery, "Delivery", messageType, winner, loser, text);

    /// <summary>
    /// A message type's declared <see cref="MessageOrdering"/> that the configuration, as built, does not keep, or two
    /// declarations of it that differ (jasperfx#1438): a <see cref="HotspotOrigin.SourceDisagreement"/> marked
    /// <see cref="Events.EventModeling.MessageDisagreement.Ordering"/>. The claims are as on
    /// <see cref="DeliveryDisagreement"/>.
    /// </summary>
    /// <param name="messageType">The message type's name.</param>
    /// <param name="winner">The claim that stands: the value inferred from the configuration, or the declaration a merge kept.</param>
    /// <param name="loser">The claim it contradicts: the declaration, or the declaration a merge dropped.</param>
    /// <param name="text">The text to show; by default the two claims, as every disagreement renders them.</param>
    public static HotspotDescriptor OrderingDisagreement(string messageType, EventModelClaim winner,
        EventModelClaim loser, string? text = null)
        => messageDisagreement(Events.EventModeling.MessageDisagreement.Ordering, "Ordering", messageType, winner, loser, text);

    private static HotspotDescriptor messageDisagreement(MessageDisagreement kind, string subject, string messageType,
        EventModelClaim winner, EventModelClaim loser, string? text)
    {
        if (string.IsNullOrWhiteSpace(messageType)) throw new ArgumentException("A message type needs a name", nameof(messageType));
        ArgumentNullException.ThrowIfNull(winner);
        ArgumentNullException.ThrowIfNull(loser);

        return new HotspotDescriptor(HotspotOrigin.SourceDisagreement,
            string.IsNullOrWhiteSpace(text) ? TextFor($"{subject} of {messageType}", winner, loser) : text)
        {
            WinningClaim = winner,
            LosingClaim = loser,
            MessageType = messageType,
            MessageDisagreement = kind,
        };
    }

    /// <summary>
    /// A command slice's declared consistency boundary that the code does not read (jasperfx#1445): the event types
    /// a read declares with <c>.Of&lt;…&gt;()</c> (<see cref="BoundaryReadDescriptor.EventTypes"/>) against the event
    /// types a derived source says the code reads through it (<see cref="BoundaryReadDescriptor.DerivedEventTypes"/>).
    /// A <see cref="HotspotOrigin.SourceDisagreement"/> on <see cref="EventModelRole.Reads"/>, marked with
    /// <see cref="BoundaryReadType"/>.
    /// </summary>
    /// <remarks>
    /// Raised by <see cref="EventModelSliceDescriptor.BoundaryDisagreements"/>, computed on every read, never by a
    /// merge: both sides stay on the merged read, so the hotspot goes away as soon as the declaration or the code
    /// is corrected.
    /// </remarks>
    /// <param name="readType">The model or projection read, by name.</param>
    /// <param name="derived">What the code reads: the claim that stands, since the code is what ships.</param>
    /// <param name="declared">What the declaration names.</param>
    /// <param name="text">The text to show; by default the two claims, as every disagreement renders them.</param>
    public static HotspotDescriptor BoundaryDisagreement(string readType, EventModelClaim derived,
        EventModelClaim declared, string? text = null)
    {
        if (string.IsNullOrWhiteSpace(readType)) throw new ArgumentException("A boundary read needs a type name", nameof(readType));
        ArgumentNullException.ThrowIfNull(derived);
        ArgumentNullException.ThrowIfNull(declared);

        return new HotspotDescriptor(HotspotOrigin.SourceDisagreement,
            string.IsNullOrWhiteSpace(text) ? TextFor($"Boundary of {readType}", derived, declared) : text)
        {
            Role = EventModelRole.Reads,
            WinningClaim = derived,
            LosingClaim = declared,
            BoundaryReadType = readType,
        };
    }

    /// <summary>
    /// The standard question for a message nobody declared a delivery guarantee for that crosses a commit boundary
    /// (jasperfx#1438): a <see cref="Question"/> whose text is <see cref="MessageDeliveryDescriptor.UndeclaredQuestion"/>,
    /// with <see cref="MessageType"/> set. Whether it applies is the deriving source's decision.
    /// </summary>
    /// <param name="messageType">The message type's name.</param>
    public static HotspotDescriptor UndeclaredDelivery(string messageType)
        => Question(MessageDeliveryDescriptor.UndeclaredQuestion(messageType)) with { MessageType = messageType.Trim() };

    /// <summary>
    /// An Example Mapping question on a slice — a <see cref="HotspotOrigin.Prose"/> hotspot marked
    /// <see cref="IsQuestion"/> (jasperfx#1307). A question is a conversation, not a test: nothing retires it but
    /// the person who answers it.
    /// </summary>
    /// <param name="text">The question, as asked.</param>
    public static HotspotDescriptor Question(string text)
        => new(HotspotOrigin.Prose, text) { IsQuestion = true };

    /// <summary>
    /// A hotspot for a specification claiming a rule the slice does not declare — see
    /// <see cref="HotspotOrigin.UndeclaredRule"/> (jasperfx#1307).
    /// </summary>
    /// <param name="rule">The rule the specification claims.</param>
    /// <param name="specificationIdentity">The <c>{Feature}/{Scenario}</c> identity of a specification claiming it, when the caller knows one.</param>
    public static HotspotDescriptor UndeclaredRule(string rule, string? specificationIdentity = null)
        => new(HotspotOrigin.UndeclaredRule,
            $"A specification claims the rule '{rule}', which the slice does not declare. Declare it with Rule(\"{rule}\"), or correct the claim",
            specificationIdentity)
        {
            Rule = rule,
        };

    /// <summary>
    /// A hotspot for a declared rule no specification claims — see <see cref="HotspotOrigin.UnclaimedRule"/>
    /// (jasperfx#1307).
    /// </summary>
    /// <param name="rule">The rule the slice declares.</param>
    public static HotspotDescriptor UnclaimedRule(string rule)
        => new(HotspotOrigin.UnclaimedRule, $"The rule '{rule}' has no example: no specification claims it")
        {
            Rule = rule,
        };

    /// <summary>
    /// A hotspot for a hint marked as a guess — see <see cref="HotspotOrigin.InferredHint"/> (jasperfx#1308).
    /// </summary>
    /// <param name="hint">The marked hint.</param>
    /// <param name="text">The hint and where it stands, rendered.</param>
    public static HotspotDescriptor InferredHint(InferredHintDescriptor hint, string text)
    {
        ArgumentNullException.ThrowIfNull(hint);
        return new HotspotDescriptor(HotspotOrigin.InferredHint, text) { Role = hint.Role };
    }

    /// <summary>
    /// A hotspot for a specification refusing for a reason the slice does not declare — see
    /// <see cref="HotspotOrigin.UndeclaredRejection"/> (jasperfx#1297).
    /// </summary>
    /// <param name="reason">The rejection reason the specification named.</param>
    /// <param name="specificationIdentity">The <c>{Feature}/{Scenario}</c> identity of the specification, when the caller knows it.</param>
    public static HotspotDescriptor UndeclaredRejection(string reason, string? specificationIdentity = null)
        => new(HotspotOrigin.UndeclaredRejection,
            $"A specification refuses with '{reason}', which the slice does not declare. Declare it with Refuses(\"{reason}\")",
            specificationIdentity)
        {
            Role = EventModelRole.RejectionReasons,
        };

    /// <summary>
    /// A hotspot for a field whose value comes from nowhere the model can see — see
    /// <see cref="HotspotOrigin.IncompleteInformation"/> (jasperfx#1299).
    /// </summary>
    /// <param name="sliceName">The slice the field is read or written in.</param>
    /// <param name="typeName">The type the field belongs to.</param>
    /// <param name="fieldName">The field.</param>
    /// <param name="text">The question, rendered.</param>
    public static HotspotDescriptor IncompleteInformation(string sliceName, string typeName, string fieldName, string text)
        => new(HotspotOrigin.IncompleteInformation, text)
        {
            Role = EventModelRole.Fields,
            SliceName = sliceName,
            Field = $"{typeName}.{fieldName}",
        };

    /// <summary>A hotspot for a specification that is pending (jasperfx#689).</summary>
    public static HotspotDescriptor PendingSpecification(string specificationIdentity)
        => new(HotspotOrigin.PendingSpecification, specificationIdentity, specificationIdentity);

    /// <summary>
    /// A specification the join could not place — see <see cref="HotspotOrigin.UnresolvedSpecification"/>
    /// (jasperfx#995). <paramref name="specificationIdentity"/> is also the hotspot's key, so the same spec
    /// reported twice is one hotspot.
    /// </summary>
    public static HotspotDescriptor UnresolvedSpecification(string specificationIdentity, string reason)
        => new(HotspotOrigin.UnresolvedSpecification, $"Specification '{specificationIdentity}' {reason}",
            specificationIdentity);

    /// <summary>
    /// A slice carrying <paramref name="role"/>, which its <paramref name="pattern"/> rules out — see
    /// <see cref="HotspotOrigin.PatternViolation"/> (jasperfx#1003).
    /// </summary>
    /// <param name="pattern">The slice's pattern.</param>
    /// <param name="role">The role the pattern rules out.</param>
    /// <param name="value">Display rendering of what the slice claims for that role.</param>
    public static HotspotDescriptor PatternViolation(SlicePattern pattern, EventModelRole role, string value)
        => new(HotspotOrigin.PatternViolation, $"{role}: a {pattern} slice changes no state, but this one claims {value}")
        {
            Role = role,
        };

    /// <summary>A free-text prose hotspot — see <see cref="HotspotOrigin.Prose"/> (jasperfx#690).</summary>
    public static HotspotDescriptor Prose(string text)
        => new(HotspotOrigin.Prose, text);

    /// <summary>
    /// A hotspot for two sources making different claims about <paramref name="role"/>
    /// (jasperfx#704). <paramref name="winner"/> is the claim the merge kept.
    /// </summary>
    /// <remarks>
    /// The text names each claimant — the source where it attributed itself, the rung otherwise. Two
    /// unattributed sources on the <em>same</em> rung get the anonymous form instead, because
    /// "Declared claims Automation; Declared claims Command" reads as one source contradicting
    /// itself when in fact it is two that cannot be told apart from here (jasperfx#859).
    /// </remarks>
    public static HotspotDescriptor SourceDisagreement(EventModelRole role, EventModelClaim winner,
        EventModelClaim loser)
        => new(HotspotOrigin.SourceDisagreement, TextFor(role, winner, loser))
        {
            Role = role,
            WinningClaim = winner,
            LosingClaim = loser,
        };

    /// <summary>
    /// A hotspot for two sources giving one type, or one field, different Event Model labels.
    /// <paramref name="winner"/> is the label the merge kept, and every copy of the type now shows it.
    /// </summary>
    /// <remarks>
    /// A <see cref="HotspotOrigin.SourceDisagreement"/> like any other, so a canvas lists it with the rest. A type's
    /// label disagreement has no <see cref="Role"/>, since the label is the type's wherever it appears; a field's
    /// carries <see cref="EventModelRole.Fields"/>, like the other disagreements about a type's fields.
    /// </remarks>
    /// <param name="element">What carries the label: a type's name, or <c>Type.Field</c>.</param>
    /// <param name="winner">The label kept, quoted.</param>
    /// <param name="loser">The label dropped, quoted.</param>
    /// <param name="role"><see cref="EventModelRole.Fields"/> for a field's label; null for a type's.</param>
    public static HotspotDescriptor LabelDisagreement(string element, EventModelClaim winner, EventModelClaim loser,
        EventModelRole? role = null)
        => new(HotspotOrigin.SourceDisagreement, TextFor($"Label of {element}", winner, loser))
        {
            Role = role,
            WinningClaim = winner,
            LosingClaim = loser,
        };

    private static string TextFor(EventModelRole role, EventModelClaim winner, EventModelClaim loser)
        => TextFor(role.ToString(), winner, loser);

    private static string TextFor(string subject, EventModelClaim winner, EventModelClaim loser)
    {
        if (winner.Claimant != loser.Claimant)
        {
            return $"{subject}: {winner.Claimant} claims {winner.Value}; {loser.Claimant} claims {loser.Value}";
        }

        // The same claimant on both halves. Named, that really is one source contradicting itself.
        // Unnamed, it is two sources sharing a rung that cannot be told apart from here -- and
        // rendering THAT as "Declared claims X; Declared claims Y" is the message jasperfx#859
        // records as unactionable.
        return winner.Source is null
            ? $"{subject}: two {winner.Provenance} sources disagree — kept {winner.Value}, dropped {loser.Value}"
            : $"{subject}: {winner.Source} contradicts itself — kept {winner.Value}, dropped {loser.Value}";
    }

    /// <summary>
    /// A hotspot for one source describing two different slices under the name
    /// <paramref name="sliceName"/> (jasperfx#954). <paramref name="kept"/> is the handler the merge
    /// kept; <paramref name="dropped"/> is the slice it refused to fold in. Both are
    /// <see cref="EventModelRole.HandlerType"/> claims.
    /// </summary>
    public static HotspotDescriptor SliceCollision(string sliceName, EventModelClaim kept, EventModelClaim dropped)
    {
        var source = kept.Source is null ? "One source" : kept.Source;

        return new HotspotDescriptor(HotspotOrigin.SliceCollision,
            $"{source} describes two slices named '{sliceName}' with different handlers — kept {kept.Value}, " +
            $"not folded: {dropped.Value}. Give each its own name, e.g. by declaring its Domain.")
        {
            Role = EventModelRole.HandlerType,
            WinningClaim = kept,
            LosingClaim = dropped,
        };
    }

    /// <summary>
    /// A hotspot for several of <paramref name="serviceName"/>'s Event Models being folded into one
    /// (jasperfx#837).
    /// </summary>
    /// <param name="serviceName">The service whose models were folded.</param>
    /// <param name="modelNames">Every model that went in, in order.</param>
    public static HotspotDescriptor ModelCollapse(string serviceName, IEnumerable<string> modelNames)
    {
        var names = modelNames as IReadOnlyList<string> ?? modelNames.ToList();

        return new HotspotDescriptor(HotspotOrigin.ModelCollapse,
            $"{serviceName} hosts several Event Models and they were collapsed into one: {string.Join(", ", names)}")
        {
            ServiceName = serviceName,
            CollapsedModelNames = names,
        };
    }

    // jasperfx#853. CollapsedModelNames is the one member that is a collection, and the
    // compiler-generated equality a record gives you compares a collection by REFERENCE -- so two
    // descriptors naming the same models in the same order would be unequal, and a round trip
    // through JSON would never equal what went in. The merge's own de-duplication keys on
    // Origin + Text rather than on equality, so nothing depended on the generated version; this
    // keeps equality meaning what the rest of the type promises.
    //
    // ⚠ Every member has to be listed here, including any added later.

    /// <summary>Value equality, comparing <see cref="CollapsedModelNames"/> element-wise.</summary>
    public bool Equals(HotspotDescriptor? other)
        => other is not null
           && Origin == other.Origin
           && Text == other.Text
           && SpecificationIdentity == other.SpecificationIdentity
           && Role == other.Role
           && WinningClaim == other.WinningClaim
           && LosingClaim == other.LosingClaim
           && ServiceName == other.ServiceName
           && SliceName == other.SliceName
           && Field == other.Field
           && Rule == other.Rule
           && IsQuestion == other.IsQuestion
           && MessageType == other.MessageType
           && MessageDisagreement == other.MessageDisagreement
           && BoundaryReadType == other.BoundaryReadType
           && CollapsedModelNames.SequenceEqual(other.CollapsedModelNames, StringComparer.Ordinal);

    /// <inheritdoc />
    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Origin);
        hash.Add(Text);
        hash.Add(SpecificationIdentity);
        hash.Add(Role);
        hash.Add(WinningClaim);
        hash.Add(LosingClaim);
        hash.Add(ServiceName);
        hash.Add(SliceName);
        hash.Add(Field);
        hash.Add(Rule);
        hash.Add(IsQuestion);
        hash.Add(MessageType);
        hash.Add(MessageDisagreement);
        hash.Add(BoundaryReadType);
        foreach (var name in CollapsedModelNames) hash.Add(name, StringComparer.Ordinal);

        return hash.ToHashCode();
    }
}
