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
    /// Losing the message is acceptable and nothing waits for it. A price ticker, a cache refresh. A guarantee is a
    /// floor, and this one asks nothing of the configuration, so every configuration keeps it.
    /// </summary>
    FireAndForget,

    /// <summary>
    /// The message is never processed twice, at the price of sometimes not at all: an inline sender that does not
    /// redeliver, and an inline or buffered listener that does not retry and that nothing redelivers to. The one
    /// guarantee a stronger configuration does not keep, since any redelivery can process the message twice.
    /// </summary>
    AtMostOnce,

    /// <summary>
    /// The message is never lost, and may arrive more than once: a durable sender with the outbox, so it commits
    /// with the work that sent it, and on the listening side a durable listener with the inbox, or an inline or
    /// buffered listener that acknowledges a message only after handling it on a broker that redelivers what is not
    /// acknowledged (<see cref="MessageEndpointObservation.AcknowledgesAfterHandling"/>).
    /// </summary>
    AtLeastOnce,

    /// <summary>
    /// <see cref="AtLeastOnce"/> delivery plus explicit de-duplication on the listener
    /// (<see cref="MessageEndpointObservation.Deduplicated"/>), so a redelivered message has no second effect. An
    /// idempotent handler is not enough on its own: only de-duplication the listener reports counts.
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
/// Where a message's delivery guarantee or ordering on <see cref="MessageDeliveryDescriptor"/> comes from (jasperfx#1438):
/// <see cref="MessageDeliveryDescriptor.GuaranteeSource"/> and <see cref="MessageDeliveryDescriptor.OrderingSource"/>.
/// </summary>
public enum MessageFactSource
{
    /// <summary>Declared on the model, with nothing observed to infer from.</summary>
    Declared,

    /// <summary>Inferred from the observed configuration, with nothing declared: the model's answer, as built.</summary>
    Inferred,

    /// <summary>
    /// Declared and inferred. Whether the two agree is <see cref="MessageDeliveryDescriptor.Disagreements"/>' business.
    /// </summary>
    DeclaredAndInferred,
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

    /// <summary>
    /// A listener only: a message already handled is recognised and not handled again. The one thing that turns
    /// <see cref="DeliveryGuarantee.AtLeastOnce"/> into <see cref="DeliveryGuarantee.EffectivelyOnce"/>; Wolverine
    /// sets it for a handler marked <c>[Deduplicated]</c>.
    /// </summary>
    public bool Deduplicated { get; init; }

    /// <summary>
    /// An <see cref="EndpointDurability.Inline"/> or <see cref="EndpointDurability.Buffered"/> listener only
    /// (jasperfx#1438, 3.29.1; buffered listeners since 3.29.2, wolverine#6715): the listener acknowledges a message to
    /// the broker only after the handler is done with it, and the broker delivers it again when it is not
    /// acknowledged, after a crash, a lost connection or a nack. The broker holds the message until it is handled, as
    /// an inbox would, so the listener delivers <see cref="DeliveryGuarantee.AtLeastOnce"/> on its side. What counts is
    /// when the acknowledgement happens, not the endpoint's mode: Wolverine sets it for an inline or native-ack
    /// listener on a broker that redelivers, and for a buffered listener that settles each message only once it is
    /// handled, such as a Kafka listener, whose committed offset never passes a record still in its buffer. A
    /// buffered listener that acknowledges on receipt does not set it, and stays lossy; a local queue has no broker
    /// behind it and never does. Ignored on a durable listener, which the inbox decides, and on a sender. False when
    /// the source does not say, which is how a source older than 3.29.1 reads.
    /// </summary>
    /// <remarks>
    /// Separate from <see cref="Redelivers"/>, which says the endpoint may try a message again after a failure, such as
    /// an error policy retrying in the process: that can process a message twice, but does nothing for a message a
    /// crash takes with it.
    /// </remarks>
    public bool AcknowledgesAfterHandling { get; init; }

    /// <summary>
    /// Whether the endpoint tries a message again after a failure, so it may be processed twice: a sender's resend, a
    /// listener's retry or requeue. Null when the source cannot tell, which never counts against
    /// <see cref="DeliveryGuarantee.AtMostOnce"/>.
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
            if (AcknowledgesAfterHandling) facts.Add("acks after handling");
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
/// <b>Declared, observed and inferred.</b> A model definition declares the guarantee and ordering with
/// <c>model.Message&lt;T&gt;()</c>; a code-derived source (Wolverine) reports <see cref="Observations"/> of the
/// endpoints the type goes through, and from those the descriptor infers what the configuration delivers as built
/// (<see cref="InferredGuarantee"/>, <see cref="InferredOrdering"/>), the weakest end deciding.
/// <see cref="EventModelDescriptor.Merge"/> folds the sources into one descriptor per type and records a declaration
/// the inference does not keep as a <see cref="HotspotDescriptor.DeliveryDisagreement"/> or
/// <see cref="HotspotDescriptor.OrderingDisagreement"/> on the model's hotspots (<see cref="Disagreements"/>). With
/// nothing declared, the inferred value is the model's answer (<see cref="GuaranteeSource"/> is
/// <see cref="MessageFactSource.Inferred"/>), and there is no disagreement. With nothing observed, as for a message that
/// never leaves the process, nothing is inferred.
/// </para>
/// <para>
/// <b>The expected configuration</b> per end (<see cref="Satisfies(DeliveryGuarantee, MessageEndpointObservation)"/>):
/// <see cref="DeliveryGuarantee.AtLeastOnce"/> needs a durable sender with the outbox, and a durable listener with the
/// inbox or an inline or buffered listener that acknowledges after handling on a broker that redelivers
/// (<see cref="MessageEndpointObservation.AcknowledgesAfterHandling"/>); <see cref="DeliveryGuarantee.EffectivelyOnce"/>
/// the same, with de-duplication on the listener; <see cref="DeliveryGuarantee.AtMostOnce"/> an inline sender that does
/// not redeliver and an inline or buffered listener that does not retry and that nothing redelivers to;
/// <see cref="DeliveryGuarantee.FireAndForget"/> nothing at all.
/// </para>
/// <para>
/// <b>A guarantee is a floor</b> (3.29.1): a configuration that delivers more than was declared keeps the declaration,
/// so a declared <see cref="DeliveryGuarantee.FireAndForget"/> on a durable route is no disagreement, and
/// <see cref="DeliveryGuarantee.EffectivelyOnce"/> keeps a declared <see cref="DeliveryGuarantee.AtLeastOnce"/>. The
/// exception is <see cref="DeliveryGuarantee.AtMostOnce"/>: any redelivery can process a message twice, so only a route
/// that never delivers it twice keeps it. Orderings are floors too.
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
    /// The guarantee the observed configuration delivers, worked out from <see cref="Observations"/> (as built). Null
    /// when nothing was observed, as for a message that never leaves the process. Computed on every read, so it goes on
    /// the wire beside <see cref="Guarantee"/> and is recomputed coming back in.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Each end either holds the message until it is done with it, so a crash cannot lose it (a durable sender with the
    /// outbox; a durable listener with the inbox, or an inline or buffered listener that acknowledges after handling on
    /// a broker that redelivers), or it can lose it. Each end either never delivers the message twice (an inline sender that
    /// does not redeliver; an inline or buffered listener that does not retry and that nothing redelivers to), or it can.
    /// </para>
    /// <para>
    /// The route delivers <see cref="DeliveryGuarantee.AtLeastOnce"/> when no end can lose the message, and
    /// <see cref="DeliveryGuarantee.EffectivelyOnce"/> when every listener also de-duplicates;
    /// <see cref="DeliveryGuarantee.AtMostOnce"/> when no end can deliver it twice; otherwise
    /// <see cref="DeliveryGuarantee.FireAndForget"/>, including an end that can lose the message on a route where
    /// another can deliver it twice. With only one end observed, that end decides. <see cref="InferredGuaranteeNote"/>
    /// names the ends that held the route below what another end delivers.
    /// </para>
    /// </remarks>
    public DeliveryGuarantee? InferredGuarantee => inferGuarantee().Guarantee;

    /// <summary>
    /// When the ends of the message disagree about what they deliver, the weak end that decided
    /// <see cref="InferredGuarantee"/>: <c>the listener on local://carts is buffered</c>. Null otherwise.
    /// </summary>
    public string? InferredGuaranteeNote => inferGuarantee().Note;

    /// <summary>Whether the guarantee was declared, inferred from the configuration, or both. Null when neither.</summary>
    public MessageFactSource? GuaranteeSource => sourceOf(Guarantee is not null, InferredGuarantee is not null);

    /// <summary>
    /// The order the observed configuration keeps, worked out from <see cref="Observations"/>: every endpoint that
    /// reports an order processing <see cref="MessageOrdering.Sequential"/>ly gives Sequential; partitioning by one
    /// member (a partitioned queue, a Kafka partition key) gives <see cref="MessageOrdering.OrderedBy"/>; anything else,
    /// <see cref="MessageOrdering.Unordered"/>. The weakest endpoint decides, and <see cref="InferredOrderingNote"/>
    /// names it. Null when nothing observed reports an order and no listener was observed.
    /// </summary>
    public MessageOrdering? InferredOrdering => inferOrdering().Ordering;

    /// <summary>The member <see cref="InferredOrdering"/> partitions by when it is <see cref="MessageOrdering.OrderedBy"/>.</summary>
    public string? InferredOrderingKey => inferOrdering().Key;

    /// <summary>When the endpoints disagree about order, the weak one that decided <see cref="InferredOrdering"/>.</summary>
    public string? InferredOrderingNote => inferOrdering().Note;

    /// <summary>
    /// Whether the ordering was declared (anything but <see cref="MessageOrdering.Unordered"/>), inferred from the
    /// configuration, or both. Null when neither.
    /// </summary>
    public MessageFactSource? OrderingSource
        => sourceOf(Ordering != MessageOrdering.Unordered, InferredOrdering is not null);

    /// <summary>The model's answer: the declared guarantee, else the inferred one.</summary>
    [JsonIgnore]
    public DeliveryGuarantee? EffectiveGuarantee => Guarantee ?? InferredGuarantee;

    /// <summary>The model's answer: the declared ordering when one was declared, else the inferred one, else Unordered.</summary>
    [JsonIgnore]
    public MessageOrdering EffectiveOrdering
        => Ordering != MessageOrdering.Unordered ? Ordering : InferredOrdering ?? MessageOrdering.Unordered;

    /// <summary>The key of <see cref="EffectiveOrdering"/> when it is <see cref="MessageOrdering.OrderedBy"/>.</summary>
    [JsonIgnore]
    public string? EffectiveOrderingKey => Ordering != MessageOrdering.Unordered ? OrderingKey : InferredOrderingKey;

    private static MessageFactSource? sourceOf(bool declared, bool inferred)
        => (declared, inferred) switch
        {
            (true, true) => MessageFactSource.DeclaredAndInferred,
            (true, false) => MessageFactSource.Declared,
            (false, true) => MessageFactSource.Inferred,
            _ => null,
        };

    private (DeliveryGuarantee? Guarantee, string? Note) inferGuarantee()
    {
        if (Observations.Count == 0) return (null, null);

        var ends = Observations.Select(x => (Observation: x, Facts: factsOf(x))).ToList();
        var listeners = ends.Where(x => x.Observation.Side == MessageEndpointSide.Listener).ToList();

        // No end can lose it: at least once, effectively once when every listener de-duplicates. No end can deliver it
        // twice: at most once. An end that loses it on a route where another redelivers it: neither
        DeliveryGuarantee guarantee;
        if (ends.All(x => x.Facts.Lossless))
        {
            guarantee = listeners.Count > 0 && listeners.All(x => x.Facts.Deduplicates)
                ? DeliveryGuarantee.EffectivelyOnce
                : DeliveryGuarantee.AtLeastOnce;
        }
        else
        {
            guarantee = ends.All(x => x.Facts.NeverTwice) ? DeliveryGuarantee.AtMostOnce : DeliveryGuarantee.FireAndForget;
        }

        // What each end delivers on its own, for the note. A durable sender with the outbox limits nothing when
        // listeners are observed (they decide whether a redelivery is de-duplicated)
        var levels = ends.Select(x => (x.Observation, x.Facts,
            Level: x.Observation.Side == MessageEndpointSide.Sender && x.Facts.Lossless && listeners.Count > 0
                ? (DeliveryGuarantee?)null
                : levelOf(x.Observation, x.Facts))).ToList();

        // The note names the weak ends, when another end would have delivered more. A durable sender with the outbox
        // counts as AtLeastOnce here, so plain at-least-once delivery has no note
        if (!levels.Any(x => (x.Level ?? DeliveryGuarantee.AtLeastOnce) > guarantee)) return (guarantee, null);

        var weak = levels.Where(x => x.Level == guarantee).Select(x => weakness(x.Observation)).ToList();
        if (weak.Count == 0)
        {
            // No end is this weak on its own: one end can lose the message and another can deliver it twice
            weak = levels.Where(x => !x.Facts.Lossless).Select(x => weakness(x.Observation))
                .Concat(levels.Where(x => x.Facts.Lossless && !x.Facts.NeverTwice).Select(x => twice(x.Observation)))
                .ToList();
        }

        var note = string.Join("; ", weak);
        return (guarantee, string.IsNullOrEmpty(note) ? null : note);
    }

    // What one end does to a message on its own: whether a crash can lose it there, whether it can deliver or handle it
    // twice, and whether it de-duplicates (a listener only)
    private readonly record struct EndFacts(bool Lossless, bool NeverTwice, bool Deduplicates);

    private static EndFacts factsOf(MessageEndpointObservation observation)
    {
        if (observation.Side == MessageEndpointSide.Sender)
        {
            // The outbox sends again whatever was not acknowledged
            if (observation.Durability == EndpointDurability.Durable && observation.UsesOutbox) return new(true, false, false);

            // An inline send happens once unless something retries it; a buffered sender, or a durable one with no
            // outbox, keeps nothing and may send again
            return observation.Durability == EndpointDurability.Inline
                ? new(false, observation.Redelivers != true, false)
                : new(false, false, false);
        }

        // The inbox, or the broker until the listener acknowledges, holds the message until it is handled, and hands it
        // over again after a crash
        if (HoldsUntilHandled(observation)) return new(true, false, observation.Deduplicated);

        return observation.Durability is EndpointDurability.Inline or EndpointDurability.Buffered
            ? new(false, observation.Redelivers != true, false)
            : new(false, false, false);
    }

    /// <summary>
    /// Whether a listener keeps a message safe until it is handled, so a crash cannot lose it: a durable listener with
    /// the inbox, or an inline or buffered listener that acknowledges after handling on a broker that redelivers
    /// (<see cref="MessageEndpointObservation.AcknowledgesAfterHandling"/>). It is when the listener acknowledges that
    /// decides, not its mode (3.29.2): a buffered listener that acknowledges on receipt can still lose what sits in its
    /// buffer. False for a sender.
    /// </summary>
    public static bool HoldsUntilHandled(MessageEndpointObservation observation)
    {
        ArgumentNullException.ThrowIfNull(observation);
        if (observation.Side != MessageEndpointSide.Listener) return false;

        return (observation.Durability == EndpointDurability.Durable && observation.UsesInbox)
               || (observation.Durability is EndpointDurability.Inline or EndpointDurability.Buffered
                   && observation.AcknowledgesAfterHandling);
    }

    private static DeliveryGuarantee levelOf(MessageEndpointObservation observation, EndFacts facts)
    {
        if (facts.Lossless)
        {
            return observation.Side == MessageEndpointSide.Listener && facts.Deduplicates
                ? DeliveryGuarantee.EffectivelyOnce
                : DeliveryGuarantee.AtLeastOnce;
        }

        return facts.NeverTwice ? DeliveryGuarantee.AtMostOnce : DeliveryGuarantee.FireAndForget;
    }

    // The weak end, in words: "the listener on local://carts is buffered"
    private static string weakness(MessageEndpointObservation observation)
    {
        var sender = observation.Side == MessageEndpointSide.Sender;
        var what = (observation.Durability, sender) switch
        {
            (EndpointDurability.Durable, true) when !observation.UsesOutbox => "is durable but does not use the outbox",
            (EndpointDurability.Durable, false) when !observation.UsesInbox => "is durable but does not use the inbox",
            (EndpointDurability.Durable, false) when !observation.Deduplicated => "does not de-duplicate",
            (EndpointDurability.Durable, _) => "is durable",
            (EndpointDurability.Inline or EndpointDurability.Buffered, false) when observation.AcknowledgesAfterHandling && !observation.Deduplicated => "does not de-duplicate",
            (EndpointDurability.Inline or EndpointDurability.Buffered, false) when observation.AcknowledgesAfterHandling => "acknowledges after handling",
            (EndpointDurability.Buffered, _) when observation.Redelivers == true => sender ? "is buffered and redelivers" : "is buffered and retries",
            (EndpointDurability.Buffered, _) => "is buffered",
            (EndpointDurability.Inline, _) when observation.Redelivers == true => sender ? "is inline and redelivers" : "is inline and retries",
            _ => "is inline",
        };

        return $"{endpointName(observation)} {what}";
    }

    // An end that can deliver the message twice, in words: "the listener on rabbitmq://queue/carts may handle it twice"
    private static string twice(MessageEndpointObservation observation)
    {
        var what = observation.Side == MessageEndpointSide.Sender
            ? "may send it twice from the outbox"
            : observation.Durability == EndpointDurability.Durable
                ? "may handle it twice from the inbox"
                : "may handle it twice when the broker redelivers it";

        return $"{endpointName(observation)} {what}";
    }

    private static string endpointName(MessageEndpointObservation observation)
    {
        var side = observation.Side == MessageEndpointSide.Sender ? "sender" : "listener";
        return string.IsNullOrWhiteSpace(observation.Endpoint) ? $"the {side}" : $"the {side} on {observation.Endpoint}";
    }

    private (MessageOrdering? Ordering, string? Key, string? Note) inferOrdering()
    {
        if (Observations.Count == 0) return (null, null, null);

        var reporting = Observations.Where(x => x.Ordering is not null).ToList();
        if (reporting.Count == 0)
        {
            // A listener that says nothing about order processes in parallel; a lone sender leaves order to whoever
            // receives the message, so nothing is inferred
            return Observations.Any(x => x.Side == MessageEndpointSide.Listener) ? (MessageOrdering.Unordered, null, null) : (null, null, null);
        }

        var unordered = reporting.Where(x => x.Ordering == MessageOrdering.Unordered).ToList();
        if (unordered.Count > 0)
        {
            var note = unordered.Count < reporting.Count
                ? string.Join("; ", unordered.Select(x => $"{endpointName(x)} processes in parallel"))
                : null;
            return (MessageOrdering.Unordered, null, note);
        }

        var partitioned = reporting.Where(x => x.Ordering == MessageOrdering.OrderedBy).ToList();
        if (partitioned.Count == 0) return (MessageOrdering.Sequential, null, null);

        var keys = partitioned.Select(x => x.OrderingKey?.Trim()).Where(x => !string.IsNullOrEmpty(x))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (keys.Count > 1)
        {
            return (MessageOrdering.Unordered, null,
                $"the endpoints partition by different members: {string.Join(", ", keys)}");
        }

        var weak = partitioned.Count < reporting.Count
            ? string.Join("; ", partitioned.Select(x => $"{endpointName(x)} only keeps order per {x.OrderingKey ?? "key"}"))
            : null;
        return (MessageOrdering.OrderedBy, keys.SingleOrDefault(), weak);
    }

    /// <summary>
    /// Whether the configuration delivering <paramref name="inferred"/> keeps the <paramref name="declared"/>
    /// guarantee. A guarantee is a floor: <see cref="DeliveryGuarantee.FireAndForget"/> is kept by anything,
    /// <see cref="DeliveryGuarantee.AtLeastOnce"/> by AtLeastOnce or <see cref="DeliveryGuarantee.EffectivelyOnce"/>,
    /// and EffectivelyOnce by itself. The exception is <see cref="DeliveryGuarantee.AtMostOnce"/>, kept only by
    /// AtMostOnce: the stronger guarantees redeliver, and any redelivery can process the message twice.
    /// </summary>
    public static bool InferredSatisfies(DeliveryGuarantee declared, DeliveryGuarantee inferred)
        => declared switch
        {
            DeliveryGuarantee.FireAndForget => true,
            DeliveryGuarantee.AtMostOnce => inferred == DeliveryGuarantee.AtMostOnce,
            DeliveryGuarantee.AtLeastOnce => inferred is DeliveryGuarantee.AtLeastOnce or DeliveryGuarantee.EffectivelyOnce,
            DeliveryGuarantee.EffectivelyOnce => inferred == DeliveryGuarantee.EffectivelyOnce,
            _ => declared == inferred,
        };

    /// <summary>
    /// Whether the configuration keeping <paramref name="inferred"/> keeps the <paramref name="declared"/> ordering. An
    /// ordering is a floor, so a stronger order than declared keeps it:
    /// <see cref="MessageOrdering.Unordered"/> asks for nothing; Sequential processing keeps every ordering; processing
    /// ordered by a key keeps <see cref="MessageOrdering.OrderedBy"/> the same key (ignoring case, and matching when
    /// either side cannot name it).
    /// </summary>
    public static bool InferredSatisfies(MessageOrdering declared, string? declaredKey, MessageOrdering inferred,
        string? inferredKey)
        => declared switch
        {
            MessageOrdering.Unordered => true,
            MessageOrdering.Sequential => inferred == MessageOrdering.Sequential,
            MessageOrdering.OrderedBy => inferred == MessageOrdering.Sequential
                                         || (inferred == MessageOrdering.OrderedBy && sameKey(declaredKey, inferredKey)),
            _ => true,
        };

    private static bool sameKey(string? first, string? second)
        => string.IsNullOrWhiteSpace(first) || string.IsNullOrWhiteSpace(second)
           || string.Equals(first.Trim(), second.Trim(), StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The disagreements between the declaration and what the configuration delivers as built: a
    /// <see cref="HotspotDescriptor.DeliveryDisagreement"/> when <see cref="InferredGuarantee"/> does not keep the
    /// declared <see cref="Guarantee"/>, an <see cref="HotspotDescriptor.OrderingDisagreement"/> when
    /// <see cref="InferredOrdering"/> does not keep the declared <see cref="Ordering"/>. Each names both values and the
    /// endpoint: the weak end when the ends disagree, otherwise every observed endpoint. Empty when nothing is
    /// declared, or nothing inferred.
    /// </summary>
    /// <remarks>
    /// The inferred value is the winning claim, because it is what runs, and the declaration the losing one, as in
    /// every disagreement between the code and the model. <see cref="EventModelDescriptor.Merge"/> records these on the
    /// model's <see cref="EventModelDescriptor.Hotspots"/>; a source can call this itself to raise them sooner.
    /// </remarks>
    public IReadOnlyList<HotspotDescriptor> Disagreements()
    {
        if (!IsDeclared || Observations.Count == 0) return Array.Empty<HotspotDescriptor>();

        var declaredRung = Provenance ?? EventModelProvenance.Declared;
        var observedRung = Observations.Select(x => x.Provenance ?? EventModelProvenance.Derived).Max();
        var observed = string.Join("; ", Observations.Select(x => x.Describe()));
        var hotspots = new List<HotspotDescriptor>();

        if (Guarantee is { } guarantee && InferredGuarantee is { } inferred && !InferredSatisfies(guarantee, inferred))
        {
            var because = InferredGuaranteeNote ?? $"observed {observed}";
            hotspots.Add(HotspotDescriptor.DeliveryDisagreement(MessageType.Name,
                new EventModelClaim(observedRung, $"{inferred} ({because})"),
                new EventModelClaim(declaredRung, guarantee.ToString()),
                $"Delivery of {MessageType.Name}: declared {guarantee}, but the configuration delivers {inferred}: {because}"));
        }

        if (Ordering != MessageOrdering.Unordered && InferredOrdering is { } ordering
            && !InferredSatisfies(Ordering, OrderingKey, ordering, InferredOrderingKey))
        {
            var declared = DescribeOrdering(Ordering, OrderingKey);
            var actual = DescribeOrdering(ordering, InferredOrderingKey);
            var because = InferredOrderingNote ?? $"observed {observed}";
            hotspots.Add(HotspotDescriptor.OrderingDisagreement(MessageType.Name,
                new EventModelClaim(observedRung, $"{actual} ({because})"),
                new EventModelClaim(declaredRung, declared),
                $"Ordering of {MessageType.Name}: declared {declared}, but the configuration is {actual}: {because}"));
        }

        return hotspots;
    }

    /// <summary>
    /// Whether <paramref name="observation"/> delivers <paramref name="guarantee"/>, by the side it is on (see the
    /// remarks on <see cref="MessageDeliveryDescriptor"/> for the table). A guarantee is a floor: an end that delivers
    /// more keeps it, except <see cref="DeliveryGuarantee.AtMostOnce"/>, which an end that can deliver the message twice
    /// never keeps. <see cref="DeliveryGuarantee.FireAndForget"/> asks nothing of an end.
    /// </summary>
    public static bool Satisfies(DeliveryGuarantee guarantee, MessageEndpointObservation observation)
    {
        ArgumentNullException.ThrowIfNull(observation);
        var facts = factsOf(observation);

        return guarantee switch
        {
            DeliveryGuarantee.AtLeastOnce => facts.Lossless,
            DeliveryGuarantee.EffectivelyOnce => facts.Lossless
                                                 && (observation.Side == MessageEndpointSide.Sender || facts.Deduplicates),
            DeliveryGuarantee.AtMostOnce => facts.NeverTwice,
            DeliveryGuarantee.FireAndForget => true,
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
            (DeliveryGuarantee.AtLeastOnce, MessageEndpointSide.Listener)
                => "a durable listener with the inbox, or an inline listener that acknowledges after handling on a broker that redelivers",
            (DeliveryGuarantee.EffectivelyOnce, MessageEndpointSide.Listener)
                => "a durable listener with the inbox, or an inline listener that acknowledges after handling on a broker that redelivers, with de-duplication",
            (DeliveryGuarantee.AtMostOnce, MessageEndpointSide.Sender) => "an inline sender that does not redeliver",
            (DeliveryGuarantee.AtMostOnce, MessageEndpointSide.Listener)
                => "an inline or buffered listener that does not retry and that nothing redelivers to",
            (DeliveryGuarantee.FireAndForget, MessageEndpointSide.Sender) => "any sender",
            (DeliveryGuarantee.FireAndForget, MessageEndpointSide.Listener) => "any listener",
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
    /// What the configuration delivers as built, in words: <c>FireAndForget, ordered by CartId (the sender on
    /// rabbitmq://queue/carts is buffered)</c>, or <c>nothing inferred</c> when nothing was observed.
    /// </summary>
    public string DescribeInference()
    {
        if (InferredGuarantee is null && InferredOrdering is null) return "nothing inferred";

        var parts = new List<string>();
        if (InferredGuarantee is { } guarantee) parts.Add(guarantee.ToString());
        if (InferredOrdering is { } ordering) parts.Add(DescribeOrdering(ordering, InferredOrderingKey));

        var notes = new[] { InferredGuaranteeNote, InferredOrderingNote }.Where(x => x is not null).ToList();
        var text = string.Join(", ", parts);
        return notes.Count == 0 ? text : $"{text} ({string.Join("; ", notes)})";
    }

    /// <summary>
    /// The message as a report shows it: a heading with the declaration — <c>CartPublished: AtLeastOnce, ordered by
    /// CartId</c> — then, when anything was observed, an <c>inferred …</c> line with what the configuration delivers as
    /// built and one <c>observed …</c> line per endpoint; else <c>nothing observed</c>. Unindented, for the caller to
    /// lay out.
    /// </summary>
    public IReadOnlyList<string> Describe()
    {
        var lines = new List<string> { $"{MessageType.Name}: {DescribeDeclaration()}" };
        if (Observations.Count == 0)
        {
            lines.Add("nothing observed");
            return lines;
        }

        lines.Add($"inferred {DescribeInference()}");
        lines.AddRange(Observations.Select(x => $"observed {x.Describe()}"));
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
