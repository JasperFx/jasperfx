// Compiled inside the consumer, like ComplianceDocuments.cs, so the nullable annotations have to be switched on here.
#nullable enable

using System;
using System.Collections.Generic;

namespace JasperFx.Events.ComplianceTests;

/// <summary>
/// The document <see cref="PatchingCompliance{TFixture}" /> patches (jasperfx#1474): one member of every shape a patch
/// operation addresses, modelled on the members of Marten's <c>Target</c> that <c>patching_api</c> uses.
/// </summary>
/// <remarks>
/// Strings rather than an enum for <see cref="Color" />, because how an enum is stored (number or text) is per-store
/// serializer configuration and a filter over it would test that rather than patching.
/// </remarks>
public class CompliancePatchTarget
{
    public Guid Id { get; set; }
    public string Color { get; set; } = string.Empty;

    public int Number { get; set; }
    public long Long { get; set; }
    public double Double { get; set; }
    public float Float { get; set; }
    public decimal Decimal { get; set; }

    public string? String { get; set; }
    public string? AnotherString { get; set; }
    public string? StringField { get; set; }

    public CompliancePatchInner? Inner { get; set; }

    public int[] NumberArray { get; set; } = [];
    public List<string> Words { get; set; } = [];
    public CompliancePatchChild[] Children { get; set; } = [];
    public CompliancePatchNested? NestedObject { get; set; }

    /// <summary>
    /// Arrays with no initializer, so a member absent from the stored JSON loads as <c>null</c> rather than hiding
    /// behind an empty collection (jasperfx#1498).
    /// </summary>
    public int[]? OptionalNumbers { get; set; }

    /// <inheritdoc cref="OptionalNumbers" />
    public CompliancePatchChild[]? OptionalChildren { get; set; }

    public Dictionary<string, int> NumberByKey { get; set; } = new();
    public Dictionary<Guid, int> NumberByGuidKey { get; set; } = new();
    public Dictionary<string, long> LongByKey { get; set; } = new();
    public Dictionary<string, double> DoubleByKey { get; set; } = new();
    public Dictionary<string, float> FloatByKey { get; set; } = new();
    public Dictionary<string, decimal> DecimalByKey { get; set; } = new();
    public Dictionary<string, CompliancePatchChild> ChildrenDictionary { get; set; } = new();

    /// <summary>A target with a populated <see cref="Inner" />, three children and one entry in the dictionary.</summary>
    public static CompliancePatchTarget Random(bool deep = false)
    {
        var target = new CompliancePatchTarget
        {
            Id = Guid.NewGuid(),
            Color = "Blue",
            Number = Shared.Next(1, 100),
            Long = Shared.Next(1, 100),
            String = "string-" + Guid.NewGuid().ToString("N").Substring(0, 8),
            AnotherString = "another-" + Guid.NewGuid().ToString("N").Substring(0, 8),
            NumberArray = [Shared.Next(0, 10), Shared.Next(10, 20), Shared.Next(20, 30)]
        };

        if (deep)
        {
            target.Inner = new CompliancePatchInner
            {
                Number = Shared.Next(1, 100), String = "inner-string", AnotherString = "inner-another"
            };
            target.Children = [CompliancePatchChild.Random(), CompliancePatchChild.Random(), CompliancePatchChild.Random()];
            target.ChildrenDictionary["first"] = CompliancePatchChild.Random();
            target.NestedObject = new CompliancePatchNested
            {
                Children = [CompliancePatchChild.Random(), CompliancePatchChild.Random(), CompliancePatchChild.Random()]
            };
        }

        return target;
    }

    private static readonly Random Shared = new();
}

/// <summary>The nested object of <see cref="CompliancePatchTarget" />, for the deep-path facts.</summary>
public class CompliancePatchInner
{
    public int Number { get; set; }
    public string? String { get; set; }
    public string? AnotherString { get; set; }
}

/// <summary>A complex collection element, identified by <see cref="Id" />.</summary>
public class CompliancePatchChild
{
    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public int Number { get; set; }

    public static CompliancePatchChild Random()
        => new() { Id = Guid.NewGuid(), Name = "child-" + Guid.NewGuid().ToString("N").Substring(0, 6), Number = 1 };
}

/// <summary>A collection two levels down, for Marten's <c>remove_complex_nested_elements_by_predicate</c>.</summary>
public class CompliancePatchNested
{
    public CompliancePatchChild[] Children { get; set; } = [];
}
