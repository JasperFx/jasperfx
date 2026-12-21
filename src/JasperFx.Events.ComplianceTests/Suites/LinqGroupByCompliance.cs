#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using JasperFx.Events.Documents;
using Shouldly;
using Xunit;

namespace JasperFx.Events.ComplianceTests;

/// <summary>
/// TODO (jasperfx#1473)
/// </summary>
[RequiresCapability(nameof(DocumentStorageComplianceFixture.SupportsLinqGroupBy))]
public abstract class LinqGroupByCompliance<TFixture> : LinqComplianceSuite<TFixture>
    where TFixture : DocumentStorageComplianceFixture, new()
{
}
