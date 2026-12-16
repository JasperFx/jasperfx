using System.Text.Json.Serialization;
using JasperFx.Descriptors;

namespace JasperFx.Events.EventModeling;

/// <summary>
/// What a message type's delivery has to survive (jasperfx#1438). Declared per message type on the model with
/// <c>model.Message&lt;T&gt;().Delivery(…)</c>; every slice that publishes or handles the type inherits it.
/// </summary>
/// <remarks>
/// Appended values only: under System.Text.Json's defaults an enum goes on the wire as its number.
/// </remarks>
public enum DeliveryGuarantee
{
    /// <summary>
    /// Losing the message is acceptable and nothing waits for it: a buffered sender and a buffered listener, no
    /// storage on either side. A price ticker, a cache refresh.
    /// </summary>
    FireAndForget,

    /// <summary>
    /// The message is never processed twice, at the price of sometimes not at all: an inline sender that does not
    /// redeliver, and an inline or buffered listener.
    /// </summary>
    AtMostOnce,

    /// <summary>
    /// The message is never lost, and may arrive more than once: a durable sender with the outbox, so it commits
    /// with the work that sent it, and a durable listener with the inbox.
    /// </summary>
    AtLeastOnce,

    /// <summary>
    /// <see cref="AtLeastOnce"/> delivery plus required de-duplication on the listener, so a redelivered message
    /// has no second effect.
    /// </summary>
    EffectivelyOnce,
}

/// <summary>
/// The order a message type's messages have to be processed in (jasperfx#1438).
/// </summary>
public enum MessageOrdering
{
    /// <summary>No order needed: messages may be processed in parallel. The default, and never a disagreement.</summary>
    Unordered,

    /// <summary>Every message of the type is processed one at a time, in the order sent.</summary>
    Sequential,

    /// <summary>
    /// Messages with the same key — <see cref="MessageDeliveryDescriptor.OrderingKey"/>, a member of the message such
    /// as <c>CartId</c> — are processed in order; messages with different keys may run in parallel.
    /// </summary>
    OrderedBy,
}

/// <summary>
/// How an endpoint holds a message on its way (jasperfx#1438). Defined here so a source can report what it
/// observes without JasperFx knowing the messaging framework; Wolverine maps its endpoint modes onto these.
/// </summary>
public enum EndpointDurability
{
    /// <summary>The message is stored before it is sent or processed, and survives a crash.</summary>
    Durable,

    /// <summary>The message waits in memory, and is lost if the process stops.</summary>
    Buffered,

    /// <summary>The message is sent, or processed, as it arrives, with nothing held in between.</summary>
    Inline,
}

/// <summary>Which end of a message's journey an <see cref="MessageEndpointObservation"/> describes (jasperfx#1438).</summary>
public enum MessageEndpointSide
{
    /// <summary>An endpoint the application sends or publishes the message to.</summary>
    Sender,

    /// <summary>An endpoint the application receives the message from and handles it.</summary>
    Listener,
}

/// <summary>
/// Which declaration a delivery hotspot is about (jasperfx#1438): the structured form of
/// <see cref="HotspotDescriptor.DeliveryDisagreement"/> and <see cref="HotspotDescriptor.OrderingDisagreement"/>, on
/// <see cref="HotspotDescriptor.MessageDisagreement"/>.
/// </summary>
public enum MessageDisagreement
{
    /// <summary>The declared <see cref="DeliveryGuarantee"/> does not match how the message is sent or received.</summary>
    Delivery,

    /// <summary>The declared <see cref="MessageOrdering"/> does not match how the message is processed.</summary>
    Ordering,
}

/// <summary>
/// One endpoint a source observed a message type going through (jasperfx#1438): a sender the application routes it
/// to, or a listener it is handled from, with what that endpoint does to keep it. Reported by a code-derived source
/// such as Wolverine's onto <see cref="MessageDeliveryDescriptor.Observations"/>; the model compares it with the
/// declaration.
/// </summary>
/// <param name="Side">Whether the endpoint sends the message or receives it.</param>
/// <param name="Durability">How the endpoint holds the message.</param>
public sealed record MessageEndpointObservation(MessageEndpointSide Side, EndpointDurability Durability)
{
    /// <summary>The endpoint, for display: its URI or name. Null when the source has nothing to call it.</summary>
    public string? Endpoint { get; init; }

    /// <summary>A sender only: the message is enrolled in the outbox, so it is sent only if the work that sent it commits.</summary>
    public bool UsesOutbox { get; init; }

    /// <summary>A listener only: the message is stored in the inbox before it is handled.</summary>
    public bool UsesInbox { get; init; }

    /// <summary>A listener only: a message already handled is recognised and not handled again.</summary>
    public bool Deduplicated { get; init; }

    /// <summary>
    /// A sender only: whether it retries or resends a message after a failure, so the message may arrive twice.
    /// Null when the source cannot tell, which never counts against <see cref="DeliveryGuarantee.AtMostOnce"/>.
    /// </summary>
    public bool? Redelivers { get; init; }

    /// <summary>
    /// The order the endpoint keeps: <see cref="MessageOrdering.Unordered"/> for parallel processing,
    /// <see cref="MessageOrdering.Sequential"/> for one at a time, <see cref="MessageOrdering.OrderedBy"/> for
    /// partitioned by <see cref="OrderingKey"/>. Null when the endpoint says nothing about order, as a plain sender
    /// does; only an endpoint that reports an order is compared with a declared one.
    /// </summary>
    public MessageOrdering? Ordering { get; init; }

    /// <summary>
    /// The member messages are partitioned by when <see cref="Ordering"/> is <see cref="MessageOrdering.OrderedBy"/>,
    /// such as <c>CartId</c>. Null when the source cannot name it, which matches any declared key.
    /// </summary>
    public string? OrderingKey { get; init; }

    /// <summary>
    /// The rung of the source that observed it. Null reads as <see cref="EventModelProvenance.Derived"/>, which is
    /// what a source reading the configuration is; <see cref="EventModelDescriptor.WithProvenance"/> stamps it.
    /// </summary>
    public EventModelProvenance? Provenance { get; init; }

    /// <summary>A sending endpoint the message is routed to.</summary>
    /// <param name="durability">How the endpoint holds the message.</param>
    /// <param name="usesOutbox">Whether the message is enrolled in the outbox.</param>
    /// <param name="endpoint">The endpoint's URI or name, for display.</param>
    public static MessageEndpointObservation Sender(EndpointDurability durability, bool usesOutbox = false,
        string? endpoint = null)
        => new(MessageEndpointSide.Sender, durability) { UsesOutbox = usesOutbox, Endpoint = endpoint };

    /// <summary>A listening endpoint the message is handled from.</summary>
    /// <param name="durability">How the endpoint holds the message.</param>
    /// <param name="usesInbox">Whether the message is stored in the inbox before it is handled.</param>
    /// <param name="endpoint">The endpoint's URI or name, for display.</param>
    public static MessageEndpointObservation Listener(EndpointDurability durability, bool usesInbox = false,
        string? endpoint = null)
        => new(MessageEndpointSide.Listener, durability) { UsesInbox = usesInbox, Endpoint = endpoint };

    /// <summary>
    /// The observation as one line: <c>sender rabbitmq://queue/carts: Durable, outbox</c>,
    /// <c>listener local://carts: Buffered, no inbox, ordered by CartId</c>.
    /// </summary>
    public string Describe()
    {
        var facts = new List<string> { Durability.ToString() };
        if (Side == MessageEndpointSide.Sender)
        {
            facts.Add(UsesOutbox ? "outbox" : "no outbox");
            if (Redelivers is { } redelivers) facts.Add(redelivers ? "redelivers" : "no redelivery");
        }
        else
        {
            facts.Add(UsesInbox ? "inbox" : "no inbox");
            if (Deduplicated) facts.Add("deduplicated");
        }

        if (Ordering is { } ordering) facts.Add(MessageDeliveryDescriptor.DescribeOrdering(ordering, OrderingKey));

        var side = Side == MessageEndpointSide.Sender ? "sender" : "listener";
        var name = string.IsNullOrWhiteSpace(Endpoint) ? side : $"{side} {Endpoint}";
        return $"{name}: {string.Join(", ", facts)}";
    }
}

/// <summary>
/// A message type's declared delivery guarantee and ordering, and what the sources observed of its endpoints
/// (jasperfx#1438). Model level, on <see cref="EventModelDescriptor.Messages"/>, because Wolverine routes by message
/// type: every slice that publishes or handles the type inherits the declaration, with no per-slice override.
/// </summary>
/// <remarks>
/// <para>
/// <b>Declared and observed.</b> A model definition declares the guarantee and ordering with
/// <c>model.Message&lt;T&gt;()</c>; a code-derived source (Wolverine) reports <see cref="Observations"/> of the
/// endpoints the type goes through. <see cref="EventModelDescriptor.Merge"/> folds both into one descriptor per type
/// and records each endpoint that does not deliver what the declaration asks as a
/// <see cref="HotspotDescriptor.DeliveryDisagreement"/> or <see cref="HotspotDescriptor.OrderingDisagreement"/> on
/// the model's hotspots (<see cref="Disagreements"/>). A type nobody declared has no disagreements, however it is
/// configured.
/// </para>
/// <para>
/// <b>The expected configuration</b> (<see cref="Satisfies(DeliveryGuarantee, MessageEndpointObservation)"/>):
/// <see cref="DeliveryGuarantee.AtLeastOnce"/> needs a durable sender with the outbox and a durable listener with the
/// inbox; <see cref="DeliveryGuarantee.EffectivelyOnce"/> the same, with de-duplication on the listener;
/// <see cref="DeliveryGuarantee.AtMostOnce"/> an inline sender that does not redeliver and an inline or buffered
/// listener; <see cref="DeliveryGuarantee.FireAndForget"/> a buffered sender and a buffered listener.
/// </para>
/// </remarks>
/// <param name="MessageType">The message type, real or declared by name.</param>
public sealed record MessageDeliveryDescriptor(TypeDescriptor MessageType)
{
    /// <summary>The declared delivery guarantee. Null when none was declared.</summary>
    public DeliveryGuarantee? Guarantee { get; init; }

    /// <summary>The declared ordering. <see cref="MessageOrdering.Unordered"/>, the default, asks for nothing.</summary>
    public MessageOrdering Ordering { get; init; } = MessageOrdering.Unordered;

    /// <summary>
    /// The member of the message its messages are ordered by when <see cref="Ordering"/> is
    /// <see cref="MessageOrdering.OrderedBy"/>, such as <c>CartId</c>; otherwise null.
    /// </summary>
    public string? OrderingKey { get; init; }

    /// <summary>The endpoints the sources observed the message going through. Never null.</summary>
    public IReadOnlyList<MessageEndpointObservation> Observations { get; init; } = Array.Empty<MessageEndpointObservation>();

    /// <summary>
    /// The rung of the claim the declaration sits on, or of the source that reported the observations when nothing is
    /// declared. Null means unattributed, read as <see cref="EventModelProvenance.Declared"/>. Stamped by
    /// <see cref="EventModelDescriptor.WithProvenance"/>.
    /// </summary>
    public EventModelProvenance? Provenance { get; init; }

    /// <summary>Whether a guarantee or an ordering was declared: only a declaration is compared with the observations.</summary>
    [JsonIgnore]
    public bool IsDeclared => Guarantee is not null || Ordering != MessageOrdering.Unordered;

    /// <summary>
    /// A descriptor reporting what a source observed of <paramref name="messageType"/>, declaring nothing. What a
    /// code-derived source puts on <see cref="EventModelDescriptor.Messages"/>.
    /// </summary>
    public static MessageDeliveryDescriptor Observed(TypeDescriptor messageType,
        params IEnumerable<MessageEndpointObservation> observations)
    {
        ArgumentNullException.ThrowIfNull(messageType);
        return new MessageDeliveryDescriptor(messageType) { Observations = distinct(observations) };
    }

    /// <summary>This descriptor with one more observation; one equal to an observation already here is not added twice.</summary>
    public MessageDeliveryDescriptor Observe(MessageEndpointObservation observation)
    {
        ArgumentNullException.ThrowIfNull(observation);
        return Observations.Contains(observation) ? this : this with { Observations = [..Observations, observation] };
    }

    /// <summary>
    /// The disagreements between the declaration and the observations: one
    /// <see cref="HotspotDescriptor.DeliveryDisagreement"/> per observed endpoint that does not deliver the declared
    /// guarantee, one <see cref="HotspotDescriptor.OrderingDisagreement"/> per endpoint whose order does not keep the
    /// declared ordering. Empty when nothing is declared or nothing observed.
    /// </summary>
    /// <remarks>
    /// The observed configuration is the winning claim, because it is what runs, and the declaration the losing one,
    /// as in every disagreement between the code and the model. <see cref="EventModelDescriptor.Merge"/> records these
    /// on the model's <see cref="EventModelDescriptor.Hotspots"/>; a source can call this itself to raise them sooner.
    /// </remarks>
    public IReadOnlyList<HotspotDescriptor> Disagreements()
    {
        if (!IsDeclared || Observations.Count == 0) return Array.Empty<HotspotDescriptor>();

        var declaredRung = Provenance ?? EventModelProvenance.Declared;
        var hotspots = new List<HotspotDescriptor>();

        foreach (var observation in Observations)
        {
            var observed = new EventModelClaim(observation.Provenance ?? EventModelProvenance.Derived, observation.Describe());

            if (Guarantee is { } guarantee && !Satisfies(guarantee, observation))
            {
                var expectation = Expectation(guarantee, observation.Side);
                hotspots.Add(HotspotDescriptor.DeliveryDisagreement(MessageType.Name, observed,
                    new EventModelClaim(declaredRung, guarantee.ToString()),
                    $"Delivery of {MessageType.Name}: declared {guarantee} needs {expectation}; observed {observation.Describe()}"));
            }

            if (Ordering != MessageOrdering.Unordered && !Satisfies(Ordering, OrderingKey, observation))
            {
                var declared = DescribeOrdering(Ordering, OrderingKey);
                hotspots.Add(HotspotDescriptor.OrderingDisagreement(MessageType.Name, observed,
                    new EventModelClaim(declaredRung, declared),
                    $"Ordering of {MessageType.Name}: declared {declared} needs {Expectation(Ordering, OrderingKey)}; observed {observation.Describe()}"));
            }
        }

        return hotspots;
    }

    /// <summary>
    /// Whether <paramref name="observation"/> delivers <paramref name="guarantee"/>, by the side it is on (see the
    /// remarks on <see cref="MessageDeliveryDescriptor"/> for the table).
    /// </summary>
    public static bool Satisfies(DeliveryGuarantee guarantee, MessageEndpointObservation observation)
    {
        ArgumentNullException.ThrowIfNull(observation);
        var sender = observation.Side == MessageEndpointSide.Sender;

        return guarantee switch
        {
            DeliveryGuarantee.AtLeastOnce => sender
                ? observation.Durability == EndpointDurability.Durable && observation.UsesOutbox
                : observation.Durability == EndpointDurability.Durable && observation.UsesInbox,

            DeliveryGuarantee.EffectivelyOnce => sender
                ? observation.Durability == EndpointDurability.Durable && observation.UsesOutbox
                : observation.Durability == EndpointDurability.Durable && observation.UsesInbox && observation.Deduplicated,

            DeliveryGuarantee.AtMostOnce => sender
                ? observation.Durability == EndpointDurability.Inline && observation.Redelivers != true
                : observation.Durability is EndpointDurability.Inline or EndpointDurability.Buffered,

            DeliveryGuarantee.FireAndForget => observation.Durability == EndpointDurability.Buffered,

            _ => true,
        };
    }

    /// <summary>
    /// Whether <paramref name="observation"/> keeps <paramref name="ordering"/>. An endpoint that reports no order
    /// says nothing, and matches. Sequential processing keeps every ordering; processing ordered by a key keeps
    /// <see cref="MessageOrdering.OrderedBy"/> the same key (compared ignoring case, and matching when either side
    /// cannot name it) but not <see cref="MessageOrdering.Sequential"/>; parallel processing keeps only
    /// <see cref="MessageOrdering.Unordered"/>, which every endpoint keeps.
    /// </summary>
    public static bool Satisfies(MessageOrdering ordering, string? orderingKey, MessageEndpointObservation observation)
    {
        ArgumentNullException.ThrowIfNull(observation);
        if (observation.Ordering is not { } observed) return true;

        return ordering switch
        {
            MessageOrdering.Unordered => true,
            MessageOrdering.Sequential => observed == MessageOrdering.Sequential,
            MessageOrdering.OrderedBy => observed == MessageOrdering.Sequential
                                         || (observed == MessageOrdering.OrderedBy && sameKey(orderingKey, observation.OrderingKey)),
            _ => true,
        };

        static bool sameKey(string? declared, string? observedKey)
            => string.IsNullOrWhiteSpace(declared) || string.IsNullOrWhiteSpace(observedKey)
               || string.Equals(declared.Trim(), observedKey.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// What <paramref name="guarantee"/> needs of an endpoint on <paramref name="side"/>, in words: <c>a durable
    /// sender with the outbox</c>.
    /// </summary>
    public static string Expectation(DeliveryGuarantee guarantee, MessageEndpointSide side)
        => (guarantee, side) switch
        {
            (DeliveryGuarantee.AtLeastOnce or DeliveryGuarantee.EffectivelyOnce, MessageEndpointSide.Sender)
                => "a durable sender with the outbox",
            (DeliveryGuarantee.AtLeastOnce, MessageEndpointSide.Listener) => "a durable listener with the inbox",
            (DeliveryGuarantee.EffectivelyOnce, MessageEndpointSide.Listener)
                => "a durable listener with the inbox and de-duplication",
            (DeliveryGuarantee.AtMostOnce, MessageEndpointSide.Sender) => "an inline sender that does not redeliver",
            (DeliveryGuarantee.AtMostOnce, MessageEndpointSide.Listener) => "an inline or buffered listener",
            (DeliveryGuarantee.FireAndForget, MessageEndpointSide.Sender) => "a buffered sender",
            (DeliveryGuarantee.FireAndForget, MessageEndpointSide.Listener) => "a buffered listener",
            _ => guarantee.ToString(),
        };

    /// <summary>What <paramref name="ordering"/> needs of an endpoint, in words: <c>processing in order per CartId</c>.</summary>
    public static string Expectation(MessageOrdering ordering, string? orderingKey)
        => ordering switch
        {
            MessageOrdering.Sequential => "sequential processing",
            MessageOrdering.OrderedBy => string.IsNullOrWhiteSpace(orderingKey)
                ? "processing in order per key"
                : $"processing in order per {orderingKey}",
            _ => "nothing",
        };

    /// <summary>An ordering in words: <c>unordered</c>, <c>sequential</c>, <c>ordered by CartId</c>.</summary>
    public static string DescribeOrdering(MessageOrdering ordering, string? orderingKey)
        => ordering switch
        {
            MessageOrdering.Sequential => "sequential",
            MessageOrdering.OrderedBy => string.IsNullOrWhiteSpace(orderingKey) ? "ordered by key" : $"ordered by {orderingKey}",
            _ => "unordered",
        };

    /// <summary>
    /// The text of the standard question for a message nobody declared that crosses a commit boundary: <c>Must
    /// CartPublished commit with the slice's events? Declare its delivery guarantee: …</c>. Whether it applies is the
    /// deriving source's decision; <see cref="HotspotDescriptor.UndeclaredDelivery"/> is the hotspot.
    /// </summary>
    /// <param name="messageType">The message type's name.</param>
    public static string UndeclaredQuestion(string messageType)
    {
        if (string.IsNullOrWhiteSpace(messageType)) throw new ArgumentException("A message type needs a name", nameof(messageType));
        messageType = messageType.Trim();
        return $"Must {messageType} commit with the slice's events? Declare its delivery guarantee: " +
               $"model.Message<{messageType}>().Delivery(DeliveryGuarantee.…)";
    }

    /// <summary>
    /// The declaration in words: <c>AtLeastOnce, ordered by CartId</c>, <c>FireAndForget</c>, <c>sequential</c>, or
    /// <c>not declared</c>.
    /// </summary>
    public string DescribeDeclaration()
    {
        if (!IsDeclared) return "not declared";

        var parts = new List<string>();
        if (Guarantee is { } guarantee) parts.Add(guarantee.ToString());
        if (Ordering != MessageOrdering.Unordered || parts.Count == 0) parts.Add(DescribeOrdering(Ordering, OrderingKey));
        return string.Join(", ", parts);
    }

    /// <summary>
    /// The message as a report shows it: a heading with the declaration — <c>CartPublished: AtLeastOnce, ordered by
    /// CartId</c> — then one <c>observed …</c> line per endpoint, or <c>nothing observed</c>. Unindented, for the
    /// caller to lay out.
    /// </summary>
    public IReadOnlyList<string> Describe()
    {
        var lines = new List<string> { $"{MessageType.Name}: {DescribeDeclaration()}" };
        if (Observations.Count == 0) lines.Add("nothing observed");
        else lines.AddRange(Observations.Select(x => $"observed {x.Describe()}"));
        return lines;
    }

    /// <summary>
    /// Fold another source's descriptor of the <em>same</em> message type into this one. The observations union.
    /// A declaration on one side only is kept; two different declarations keep the higher rung's, or the first on a
    /// tie, and report the other through <paramref name="disagreement"/>. A real type replaces a declaration by name.
    /// </summary>
    public MessageDeliveryDescriptor Merge(MessageDeliveryDescriptor other, Action<HotspotDescriptor>? disagreement = null)
    {
        ArgumentNullException.ThrowIfNull(other);
        if (!EventModelSliceDescriptor.SameType(MessageType, other.MessageType))
        {
            throw new ArgumentException(
                $"Cannot merge the delivery of {other.MessageType.Name} into that of {MessageType.Name}; messages merge by type.",
                nameof(other));
        }

        var type = string.IsNullOrEmpty(MessageType.AssemblyName) && !string.IsNullOrEmpty(other.MessageType.AssemblyName)
            ? other.MessageType
            : MessageType;

        // The type's Event Model label survives whichever side's type was kept; the model merge settles two
        if (string.IsNullOrWhiteSpace(type.Label))
        {
            var label = ReferenceEquals(type, MessageType) ? other.MessageType.Label : MessageType.Label;
            if (!string.IsNullOrWhiteSpace(label)) type = type with { Label = label };
        }

        var mine = Provenance ?? EventModelProvenance.Declared;
        var theirs = other.Provenance ?? EventModelProvenance.Declared;
        var takeTheirs = theirs.Outranks(mine);

        DeliveryGuarantee? guarantee;
        if (Guarantee is null || other.Guarantee is null || Guarantee == other.Guarantee)
        {
            guarantee = Guarantee ?? other.Guarantee;
        }
        else
        {
            guarantee = takeTheirs ? other.Guarantee : Guarantee;
            var kept = new EventModelClaim(takeTheirs ? theirs : mine, guarantee.ToString()!);
            var dropped = new EventModelClaim(takeTheirs ? mine : theirs, (takeTheirs ? Guarantee : other.Guarantee).ToString()!);
            disagreement?.Invoke(HotspotDescriptor.DeliveryDisagreement(type.Name, kept, dropped));
        }

        var ordering = Ordering;
        var key = OrderingKey;
        if (Ordering == MessageOrdering.Unordered)
        {
            ordering = other.Ordering;
            key = other.OrderingKey;
        }
        else if (other.Ordering != MessageOrdering.Unordered
                 && (other.Ordering != Ordering || !string.Equals(other.OrderingKey, OrderingKey, StringComparison.OrdinalIgnoreCase)))
        {
            if (takeTheirs)
            {
                ordering = other.Ordering;
                key = other.OrderingKey;
            }

            var keptText = DescribeOrdering(ordering, key);
            var droppedText = takeTheirs ? DescribeOrdering(Ordering, OrderingKey) : DescribeOrdering(other.Ordering, other.OrderingKey);
            disagreement?.Invoke(HotspotDescriptor.OrderingDisagreement(type.Name,
                new EventModelClaim(takeTheirs ? theirs : mine, keptText),
                new EventModelClaim(takeTheirs ? mine : theirs, droppedText)));
        }

        // The rung of the declaration that survived; when neither side declares, the higher rung
        EventModelProvenance? provenance;
        if (IsDeclared && !other.IsDeclared) provenance = Provenance;
        else if (other.IsDeclared && !IsDeclared) provenance = other.Provenance;
        else provenance = takeTheirs ? other.Provenance : Provenance ?? other.Provenance;

        return new MessageDeliveryDescriptor(type)
        {
            Guarantee = guarantee,
            Ordering = ordering,
            OrderingKey = ordering == MessageOrdering.OrderedBy ? key : null,
            Observations = distinct(Observations.Concat(other.Observations)),
            Provenance = provenance,
        };
    }

    private static IReadOnlyList<MessageEndpointObservation> distinct(IEnumerable<MessageEndpointObservation>? observations)
    {
        if (observations is null) return Array.Empty<MessageEndpointObservation>();

        var list = new List<MessageEndpointObservation>();
        foreach (var observation in observations)
        {
            if (observation is not null && !list.Contains(observation)) list.Add(observation);
        }

        return list;
    }

    // A record compares a collection member by reference (the jasperfx#853 lesson); a wire descriptor wants value
    // equality so a round trip equals what went in. Every member has to be listed here, including any added later.

    /// <summary>Value equality, comparing <see cref="Observations"/> element-wise.</summary>
    public bool Equals(MessageDeliveryDescriptor? other)
        => other is not null
           && MessageType == other.MessageType
           && Guarantee == other.Guarantee
           && Ordering == other.Ordering
           && OrderingKey == other.OrderingKey
           && Provenance == other.Provenance
           && Observations.SequenceEqual(other.Observations);

    /// <inheritdoc />
    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(MessageType);
        hash.Add(Guarantee);
        hash.Add(Ordering);
        hash.Add(OrderingKey);
        hash.Add(Provenance);
        foreach (var observation in Observations) hash.Add(observation);
        return hash.ToHashCode();
    }
}
