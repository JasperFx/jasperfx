namespace JasperFx.Events.EventModeling;

/// <summary>
/// What kind of thing a specification body's one act is (jasperfx#1300). Closed: a writer switches over the
/// kinds, and a kind it has no words for is a reported gap, never a guess. One member per Bobcat act record
/// (<c>MessageReceived</c>, <c>MessagePublished</c>, <c>HttpRequest</c>, <c>ReadModelQueried</c>,
/// <c>TimeAdvances</c>, <c>ForeignEventReceived</c>, <c>ScheduledMessagesExecute</c>).
/// </summary>
/// <remarks>
/// Goes over the wire as an integer under the STJ defaults, so append new members; never renumber.
/// </remarks>
public enum SpecificationActKind
{
    /// <summary>A message (a command) handled: <c>WhenReceived</c>.</summary>
    MessageReceived = 0,

    /// <summary>A message published to the bus: <c>WhenPublished</c>.</summary>
    MessagePublished = 1,

    /// <summary>An HTTP request: the verb, the route, and the body type when the route takes one.</summary>
    HttpRequest = 2,

    /// <summary>A read model queried with parameters: the outcome depends on how the view is asked.</summary>
    ReadModelQueried = 3,

    /// <summary>Time advancing, as the source wrote it (<c>WhenTimePasses</c>).</summary>
    TimeAdvances = 4,

    /// <summary>An event from another system entering a translation slice.</summary>
    ForeignEventReceived = 5,

    /// <summary>The scheduled messages executing (<c>WhenScheduledMessagesAreExecuted</c>).</summary>
    ScheduledMessagesExecute = 6,
}

/// <summary>
/// The one act of a specification body (jasperfx#1300): its <see cref="Kind"/> and the payload that kind
/// carries. One flat record rather than a type per kind, so it serializes with no discriminator and an
/// older viewer reads a kind it does not know as a line it cannot draw rather than a failed payload.
/// </summary>
/// <remarks>
/// Which members a kind fills, against Bobcat's records:
/// <list type="table">
///   <item><term><see cref="SpecificationActKind.MessageReceived"/>, <see cref="SpecificationActKind.MessagePublished"/></term>
///     <description><see cref="Subject"/> is the message (<c>Message</c>), <see cref="Values"/> its values.</description></item>
///   <item><term><see cref="SpecificationActKind.HttpRequest"/></term>
///     <description><see cref="Method"/>, <see cref="Route"/>, <see cref="Subject"/> is the body type (<c>Body</c>, null when the route takes none), <see cref="Values"/> the body's values, <see cref="RouteValues"/> the route's.</description></item>
///   <item><term><see cref="SpecificationActKind.ReadModelQueried"/></term>
///     <description><see cref="Subject"/> is the read model (<c>ReadModel</c>), <see cref="Values"/> the parameters (<c>Parameters</c>).</description></item>
///   <item><term><see cref="SpecificationActKind.TimeAdvances"/></term>
///     <description><see cref="By"/>, as the source wrote it.</description></item>
///   <item><term><see cref="SpecificationActKind.ForeignEventReceived"/></term>
///     <description><see cref="Subject"/> is the event (<c>Event</c>), <see cref="Values"/> its values.</description></item>
///   <item><term><see cref="SpecificationActKind.ScheduledMessagesExecute"/></term>
///     <description>Nothing else.</description></item>
/// </list>
/// </remarks>
/// <param name="Kind">What kind of act this is.</param>
public sealed record SpecificationActDescriptor(SpecificationActKind Kind)
{
    private IReadOnlyDictionary<string, string> _values = SpecificationBody.NoValues;
    private IReadOnlyDictionary<string, string> _routeValues = SpecificationBody.NoValues;

    /// <summary>
    /// The message received or published, the HTTP body type, the read model queried, or the foreign event, by
    /// name. Null for a body-less HTTP request, a clock move and a scheduled run.
    /// </summary>
    public string? Subject { get; init; }

    /// <summary>The values the act carries, as text: a message's or body's fields, or a query's parameters. Never null.</summary>
    public IReadOnlyDictionary<string, string> Values
    {
        get => _values;
        init => _values = value ?? SpecificationBody.NoValues;
    }

    /// <summary>The HTTP verb, for <see cref="SpecificationActKind.HttpRequest"/>. Null otherwise.</summary>
    public string? Method { get; init; }

    /// <summary>The HTTP route, for <see cref="SpecificationActKind.HttpRequest"/>. Null otherwise.</summary>
    public string? Route { get; init; }

    /// <summary>Route values, for <see cref="SpecificationActKind.HttpRequest"/>. Never null.</summary>
    public IReadOnlyDictionary<string, string> RouteValues
    {
        get => _routeValues;
        init => _routeValues = value ?? SpecificationBody.NoValues;
    }

    /// <summary>How far time advances, as the source wrote it, for <see cref="SpecificationActKind.TimeAdvances"/>. Null otherwise.</summary>
    public string? By { get; init; }

    // ---- factories, one per kind --------------------------------------------------------------

    /// <summary>A message (a command) handled.</summary>
    public static SpecificationActDescriptor MessageReceived(string message, IReadOnlyDictionary<string, string>? values = null)
        => new(SpecificationActKind.MessageReceived) { Subject = message, Values = values! };

    /// <summary>A message published to the bus.</summary>
    public static SpecificationActDescriptor MessagePublished(string message, IReadOnlyDictionary<string, string>? values = null)
        => new(SpecificationActKind.MessagePublished) { Subject = message, Values = values! };

    /// <summary>An HTTP request, with the body type and its values when the route takes one.</summary>
    public static SpecificationActDescriptor HttpRequest(string method, string route, string? body = null,
        IReadOnlyDictionary<string, string>? values = null, IReadOnlyDictionary<string, string>? routeValues = null)
        => new(SpecificationActKind.HttpRequest) { Method = method, Route = route, Subject = body, Values = values!, RouteValues = routeValues! };

    /// <summary>A read model queried with parameters.</summary>
    public static SpecificationActDescriptor ReadModelQueried(string readModel, IReadOnlyDictionary<string, string>? parameters = null)
        => new(SpecificationActKind.ReadModelQueried) { Subject = readModel, Values = parameters! };

    /// <summary>Time advancing, as the source wrote it.</summary>
    public static SpecificationActDescriptor TimeAdvances(string by)
        => new(SpecificationActKind.TimeAdvances) { By = by };

    /// <summary>An event from another system entering a translation slice.</summary>
    public static SpecificationActDescriptor ForeignEventReceived(string @event, IReadOnlyDictionary<string, string>? values = null)
        => new(SpecificationActKind.ForeignEventReceived) { Subject = @event, Values = values! };

    /// <summary>The scheduled messages executing.</summary>
    public static SpecificationActDescriptor ScheduledMessagesExecute()
        => new(SpecificationActKind.ScheduledMessagesExecute);

    /// <summary>Display form, one line: <c>POST /courses/{id}/enrol EnrolStudent { StudentId: s-1 }</c>.</summary>
    public override string ToString() => Kind switch
    {
        SpecificationActKind.MessageReceived => $"{Subject}{SpecificationText.Values(Values)} received",
        SpecificationActKind.MessagePublished => $"{Subject}{SpecificationText.Values(Values)} published",
        SpecificationActKind.HttpRequest => $"{Method} {Route}{(Subject is null ? "" : $" {Subject}")}{SpecificationText.Values(Values)}",
        SpecificationActKind.ReadModelQueried => $"{Subject} queried{SpecificationText.Values(Values)}",
        SpecificationActKind.TimeAdvances => $"time advances by {By}",
        SpecificationActKind.ForeignEventReceived => $"{Subject}{SpecificationText.Values(Values)} arrives from outside",
        SpecificationActKind.ScheduledMessagesExecute => "scheduled messages execute",
        _ => Kind.ToString(),
    };
}
