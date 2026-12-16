using System.Linq.Expressions;
using JasperFx.Descriptors;

namespace JasperFx.Events.EventModeling;

/// <summary>
/// Declares how one message type has to be delivered and in what order it is processed (jasperfx#1438). Opened by
/// name with <see cref="EventModelBuilder.Message(string)"/>; <see cref="EventModelBuilder.Message{T}"/> opens the
/// typed <see cref="MessageDeliveryBuilder{T}"/>.
/// </summary>
/// <remarks>
/// <para>
/// A declaration of the model, on the <see cref="EventModelProvenance.Declared"/> rung, which every slice that
/// publishes or handles the type inherits. Once a source reports how the type is really sent and received, an
/// endpoint that does not deliver the declared guarantee or keep the declared order is a
/// <see cref="HotspotDescriptor.DeliveryDisagreement"/> or <see cref="HotspotDescriptor.OrderingDisagreement"/>.
/// </para>
/// <para>
/// Declaring the same type again replaces the earlier declaration as a whole: the new builder starts empty, and the
/// earlier one no longer counts.
/// </para>
/// </remarks>
public sealed class MessageDeliveryBuilder
{
    private DeliveryGuarantee? _guarantee;
    private MessageOrdering _ordering = MessageOrdering.Unordered;
    private string? _orderingKey;

    internal MessageDeliveryBuilder(TypeDescriptor messageType)
    {
        MessageType = messageType;
    }

    /// <summary>The message type this declares.</summary>
    public TypeDescriptor MessageType { get; }

    /// <summary>
    /// What delivering the message has to survive: <see cref="DeliveryGuarantee.FireAndForget"/>,
    /// <see cref="DeliveryGuarantee.AtMostOnce"/>, <see cref="DeliveryGuarantee.AtLeastOnce"/> or
    /// <see cref="DeliveryGuarantee.EffectivelyOnce"/>. A second call replaces the first.
    /// </summary>
    public MessageDeliveryBuilder Delivery(DeliveryGuarantee guarantee)
    {
        _guarantee = guarantee;
        return this;
    }

    /// <summary>The messages may be processed in any order, in parallel. The default, so saying it changes nothing.</summary>
    public MessageDeliveryBuilder Unordered() => ordered(MessageOrdering.Unordered, null);

    /// <summary>Every message of the type is processed one at a time, in the order sent.</summary>
    public MessageDeliveryBuilder Sequential() => ordered(MessageOrdering.Sequential, null);

    /// <summary>
    /// Messages with the same value of <paramref name="member"/> — <c>"CartId"</c> — are processed in order, and
    /// messages with different values may run in parallel.
    /// </summary>
    /// <param name="member">The name of the message's member that keys the order.</param>
    public MessageDeliveryBuilder OrderedBy(string member)
    {
        if (string.IsNullOrWhiteSpace(member))
        {
            throw new ArgumentException("Ordering by a key needs the name of the member that holds it", nameof(member));
        }

        return ordered(MessageOrdering.OrderedBy, member.Trim());
    }

    private MessageDeliveryBuilder ordered(MessageOrdering ordering, string? key)
    {
        _ordering = ordering;
        _orderingKey = key;
        return this;
    }

    /// <summary>Snapshot the declaration as a descriptor.</summary>
    public MessageDeliveryDescriptor Build()
        => new(MessageType) { Guarantee = _guarantee, Ordering = _ordering, OrderingKey = _orderingKey };
}

/// <summary>
/// <see cref="MessageDeliveryBuilder"/> for a message type that exists, so <see cref="OrderedBy(Expression{Func{T, object}})"/>
/// can name the key member by expression: <c>model.Message&lt;CartPublished&gt;().Delivery(DeliveryGuarantee.AtLeastOnce).OrderedBy(x =&gt; x.CartId)</c>
/// (jasperfx#1438).
/// </summary>
/// <typeparam name="T">The message type.</typeparam>
public sealed class MessageDeliveryBuilder<T>
{
    private readonly MessageDeliveryBuilder _inner;

    internal MessageDeliveryBuilder(MessageDeliveryBuilder inner)
    {
        _inner = inner;
    }

    /// <summary>The message type this declares.</summary>
    public TypeDescriptor MessageType => _inner.MessageType;

    /// <inheritdoc cref="MessageDeliveryBuilder.Delivery"/>
    public MessageDeliveryBuilder<T> Delivery(DeliveryGuarantee guarantee)
    {
        _inner.Delivery(guarantee);
        return this;
    }

    /// <inheritdoc cref="MessageDeliveryBuilder.Unordered"/>
    public MessageDeliveryBuilder<T> Unordered()
    {
        _inner.Unordered();
        return this;
    }

    /// <inheritdoc cref="MessageDeliveryBuilder.Sequential"/>
    public MessageDeliveryBuilder<T> Sequential()
    {
        _inner.Sequential();
        return this;
    }

    /// <summary>
    /// Messages with the same value of the member <paramref name="member"/> names — <c>x =&gt; x.CartId</c> — are
    /// processed in order, and messages with different values may run in parallel.
    /// </summary>
    /// <param name="member">A direct member of the message: <c>x =&gt; x.CartId</c>.</param>
    public MessageDeliveryBuilder<T> OrderedBy(Expression<Func<T, object?>> member)
    {
        ArgumentNullException.ThrowIfNull(member);
        _inner.OrderedBy(memberNameOf(member));
        return this;
    }

    /// <inheritdoc cref="MessageDeliveryBuilder.OrderedBy(string)"/>
    public MessageDeliveryBuilder<T> OrderedBy(string member)
    {
        _inner.OrderedBy(member);
        return this;
    }

    /// <inheritdoc cref="MessageDeliveryBuilder.Build"/>
    public MessageDeliveryDescriptor Build() => _inner.Build();

    private static string memberNameOf(LambdaExpression member)
    {
        var body = member.Body;
        while (body is UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked } unary)
        {
            body = unary.Operand;
        }

        if (body is MemberExpression { Expression: ParameterExpression } access) return access.Member.Name;

        throw new ArgumentException(
            $"'{member}' does not name a member of {typeof(T).Name}. Write x => x.CartId, or pass the member's name as a string",
            nameof(member));
    }
}
