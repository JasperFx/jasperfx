using JasperFx.Descriptors;
using JasperFx.Events.Tags;

namespace JasperFx.Events.Descriptors;

/// <summary>
/// Diagnostic mirror of an <c>ITagTypeRegistration</c>. Carries the configuration
/// shape only — no per-tag row counts or runtime state — so the descriptor can be
/// safely serialized to and from monitoring tools (e.g. CritterWatch) without
/// pulling in the live registration's behaviour.
/// </summary>
public class TagTypeDescriptor
{
    /// <summary>
    /// FullName of the strong-typed identifier type (e.g. <c>"MyApp.StudentId"</c>).
    /// </summary>
    public string TagType { get; set; } = "";

    /// <summary>
    /// FullName of the inner primitive type the tag wraps (e.g. <c>"System.String"</c>,
    /// <c>"System.Guid"</c>).
    /// </summary>
    public string SimpleType { get; set; } = "";

    /// <summary>
    /// Table-name suffix Marten / Polecat uses for the per-tag-type table
    /// (e.g. <c>"student_id"</c>).
    /// </summary>
    public string TableSuffix { get; set; } = "";

    /// <summary>
    /// FullName of the linked aggregate type when the tag has been bound to a specific
    /// aggregate via <c>ForAggregate</c>; <see langword="null"/> when unbound.
    /// </summary>
    public string? AggregateType { get; set; }

    /// <summary>
    /// jasperfx#1419: the tag type is a stream identity (<c>AsStreamIdentity()</c>), so an event a DCB boundary appends
    /// with this tag goes to the stream its value keys.
    /// </summary>
    public bool IsStreamIdentity { get; set; }

    /// <summary>
    /// jasperfx#1419: the stream-identity tag type that wins when an event carries several (<c>AsStreamIdentity(primary: true)</c>).
    /// </summary>
    public bool IsPrimaryStreamIdentity { get; set; }

    /// <summary>
    /// The descriptor of a live registration, with every field filled the way a store fills it, so a store adopting a
    /// new field (such as <see cref="IsStreamIdentity" />) only has to call this.
    /// </summary>
    public static TagTypeDescriptor For(ITagTypeRegistration registration)
    {
        ArgumentNullException.ThrowIfNull(registration);

        return new TagTypeDescriptor
        {
            TagType = registration.TagType.FullName ?? registration.TagType.Name,
            SimpleType = registration.SimpleType.FullName ?? registration.SimpleType.Name,
            TableSuffix = registration.TableSuffix,
            AggregateType = registration.AggregateType?.FullName,
            IsStreamIdentity = registration.IsStreamIdentity,
            IsPrimaryStreamIdentity = registration.IsPrimaryStreamIdentity
        };
    }
}
