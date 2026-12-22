// Compiled inside the consumer, like ComplianceDocuments.cs, so the nullable annotations have to be switched on here.
#nullable enable

using System;

namespace JasperFx.Events.ComplianceTests;

/// <summary>A strong-typed identifier wrapping an <see cref="int" /> (jasperfx#1471).</summary>
/// <remarks>
/// The same shape as <see cref="CouponCode" />: a <c>record struct</c> over one positional <c>Value</c>, which is what
/// every store's value-type detection looks for. Marten's own tests use StronglyTypedId and Vogen generated types;
/// what is shared is the shape, not the generator.
/// </remarks>
public readonly record struct BillNumber(int Value);

/// <summary>A document keyed by <see cref="BillNumber" />. Left at default, the store assigns it.</summary>
public class ComplianceBill
{
    public BillNumber Id { get; set; }
    public string Customer { get; set; } = string.Empty;
}

/// <summary>A strong-typed identifier wrapping a <see cref="long" /> (jasperfx#1471).</summary>
public readonly record struct ParcelNumber(long Value);

/// <summary>A document keyed by <see cref="ParcelNumber" />. Left at default, the store assigns it.</summary>
public class ComplianceParcel
{
    public ParcelNumber Id { get; set; }
    public string Destination { get; set; } = string.Empty;
}

/// <summary>A strong-typed identifier wrapping a <see cref="string" /> (jasperfx#1471). Never assigned by a store.</summary>
public readonly record struct VoucherCode(string Value);

/// <summary>A document keyed by <see cref="VoucherCode" />.</summary>
public class ComplianceVoucher
{
    public VoucherCode Id { get; set; }
    public string Description { get; set; } = string.Empty;
}

/// <summary>A document with a plain <see cref="int" /> identity, for the assignment facts (jasperfx#1471).</summary>
public class ComplianceCounter
{
    public int Id { get; set; }
    public string Name { get; set; } = string.Empty;
}

/// <summary>A document with a plain <see cref="long" /> identity, for the assignment facts (jasperfx#1471).</summary>
public class ComplianceTally
{
    public long Id { get; set; }
    public string Name { get; set; } = string.Empty;
}
