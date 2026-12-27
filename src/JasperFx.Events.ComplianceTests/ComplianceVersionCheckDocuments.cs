using System;
using JasperFx.Metadata;

namespace JasperFx.Events.ComplianceTests;

/// <summary>
/// A Guid-versioned document that is also soft-deleted, for the soft-delete facts of the version-checked deletes
/// (jasperfx#1503). <see cref="ISoftDeleted" /> lets a read-back of the deleted row say that it is deleted.
/// </summary>
public class ComplianceArchivedShipment : IVersioned, ISoftDeleted
{
    public Guid Id { get; set; }
    public string Supplier { get; set; } = string.Empty;

    /// <summary>The store's version for this document.</summary>
    public Guid Version { get; set; }

    public bool Deleted { get; set; }
    public DateTimeOffset? DeletedAt { get; set; }
}

/// <summary>
/// A Guid-versioned document declared conjoined, for the tenant scoping of the version-checked deletes and
/// assertions (jasperfx#1503).
/// </summary>
public class ComplianceTenantShipment : IVersioned
{
    public Guid Id { get; set; }
    public string Supplier { get; set; } = string.Empty;

    /// <summary>The store's version for this document.</summary>
    public Guid Version { get; set; }
}

/// <summary>
/// A numerically revisioned document that is also soft-deleted, for the soft-delete facts of
/// <c>DeleteExpectedRevision</c> (jasperfx#1503).
/// </summary>
public class ComplianceArchivedLedgerEntry : IRevisioned, ISoftDeleted
{
    public Guid Id { get; set; }
    public string Customer { get; set; } = string.Empty;

    /// <summary>The revision. Zero means "auto" on the way in.</summary>
    public int Version { get; set; }

    public bool Deleted { get; set; }
    public DateTimeOffset? DeletedAt { get; set; }
}
