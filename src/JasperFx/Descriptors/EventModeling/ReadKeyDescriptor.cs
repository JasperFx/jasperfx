using JasperFx.Descriptors;

namespace JasperFx.Events.EventModeling;

/// <summary>
/// Which member of a slice's command or trigger identifies a read model the slice reads (jasperfx#1427):
/// <c>Reads&lt;Inventories, AddItem&gt;(x =&gt; x.ProductId)</c> says the slice loads the <c>Inventories</c> view whose
/// identity is the command's <c>ProductId</c>. See <see cref="EventModelSliceDescriptor.ReadKeys"/>.
/// </summary>
/// <remarks>
/// <para>
/// What a scaffold needs to load the view for the handler: Wolverine writes
/// <c>[Entity(nameof(AddItem.ProductId))] Inventories inventories</c> from it.
/// </para>
/// <para>
/// Not a <see cref="BoundaryReadDescriptor"/>, which reads by a consistency <em>tag</em> and puts the slice inside a
/// Dynamic Consistency Boundary. A keyed read is a read model loaded whole by its identity, the read the slice's
/// <see cref="EventModelSliceDescriptor.ReadsFrom"/> already lists; the key only says where the identity comes from.
/// </para>
/// </remarks>
/// <param name="ReadModel">The read model read, one of the slice's <see cref="EventModelSliceDescriptor.ReadsFrom"/>.</param>
/// <param name="Member">The name of the member of the command or trigger whose value is the read model's identity.</param>
public sealed record ReadKeyDescriptor(TypeDescriptor ReadModel, string Member)
{
    /// <summary>
    /// The message <see cref="Member"/> belongs to, when the declaration named it by type — the slice's command,
    /// or its trigger. Null when the key was declared by name alone, and then it is the slice's
    /// <see cref="EventModelSliceDescriptor.CommandType"/>, else its <see cref="EventModelSliceDescriptor.TriggerType"/>.
    /// </summary>
    public TypeDescriptor? Message { get; init; }
}
