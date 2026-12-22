#nullable enable

using System;
using System.Collections.Generic;

namespace JasperFx.Events.ComplianceTests;

/// <summary>
/// A document metadata column a suite can ask a store to map onto a document member through
/// <see cref="DocumentComplianceConfig.MapMetadataTo{T}" /> (jasperfx#1488) — Marten's and Polecat's
/// <c>Schema.For&lt;T&gt;().Metadata(m =&gt; m.CorrelationId.MapTo(x =&gt; x.Member))</c>.
/// </summary>
/// <remarks>
/// The concurrency version is not here: <see cref="DocumentComplianceConfig.MapVersionTo{T}" /> owns it, because its
/// member's CLR type also names the kind of concurrency.
/// </remarks>
public enum ComplianceMetadataColumn
{
    /// <summary>When the row was last written. Mapped onto a <see cref="DateTimeOffset" /> member.</summary>
    LastModified,

    /// <summary>When the row was first written. Mapped onto a <see cref="DateTimeOffset" /> member.</summary>
    CreatedAt,

    /// <summary>The writing session's correlation id. Mapped onto a <see cref="string" /> member.</summary>
    CorrelationId,

    /// <summary>The writing session's causation id. Mapped onto a <see cref="string" /> member.</summary>
    CausationId,

    /// <summary>The writing session's user name. Mapped onto a <see cref="string" /> member.</summary>
    LastModifiedBy,

    /// <summary>
    /// The writing session's headers. Mapped onto a <see cref="Dictionary{TKey,TValue}" /> of
    /// <see cref="string" /> to <see cref="object" />.
    /// </summary>
    Headers
}

/// <summary>
/// One metadata column a suite needs mapped onto a document member. See
/// <see cref="DocumentComplianceConfig.MappedMetadataMembers" />.
/// </summary>
/// <param name="DocumentType">The document the mapping is declared on.</param>
/// <param name="Column">The metadata column.</param>
/// <param name="MemberName">The member the column is mapped onto; the fixture builds its own expression from it.</param>
public sealed record MappedMetadataDeclaration(Type DocumentType, ComplianceMetadataColumn Column, string MemberName);

/// <summary>
/// The timestamp filters a store spells with its own LINQ operators — <c>ModifiedSince</c>, <c>ModifiedBefore</c>,
/// <c>CreatedSince</c>, <c>CreatedBefore</c> — which a shared suite cannot call because each store declares them on its
/// own extension class. The fixture applies them through
/// <see cref="DocumentStorageComplianceFixture.ApplyMetadataTimestampFilter{T}" /> (jasperfx#1488).
/// </summary>
public enum ComplianceTimestampFilter
{
    /// <summary>Last modified strictly after the instant.</summary>
    ModifiedSince,

    /// <summary>Last modified strictly before the instant.</summary>
    ModifiedBefore,

    /// <summary>Created strictly after the instant.</summary>
    CreatedSince,

    /// <summary>Created strictly before the instant.</summary>
    CreatedBefore
}

/// <summary>
/// A document whose metadata reaches it only through mapped members, with no marker interface, for
/// <see cref="DocumentMetadataCompliance{TFixture}" /> (jasperfx#1488).
/// </summary>
public class ComplianceMappedMetadataNote
{
    public Guid Id { get; set; }
    public string Text { get; set; } = string.Empty;
    public DateTimeOffset LastModified { get; set; }
    public DateTimeOffset CreatedOn { get; set; }
    public string? CorrelationId { get; set; }
    public string? CausationId { get; set; }
    public string? LastModifiedBy { get; set; }
    public Dictionary<string, object>? Headers { get; set; }
}

/// <summary>
/// A plain document, declared through <see cref="DocumentComplianceConfig.TrackCreatedTimestamps{T}" />, that the
/// timestamp-filter facts of <see cref="DocumentMetadataCompliance{TFixture}" /> query (jasperfx#1488).
/// </summary>
public class ComplianceTimestampedUser
{
    public Guid Id { get; set; }
    public string UserName { get; set; } = string.Empty;
}
