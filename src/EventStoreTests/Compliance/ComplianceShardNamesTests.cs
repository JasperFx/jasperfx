using JasperFx.Events.ComplianceTests;
using JasperFx.Events.Projections;
using Shouldly;

namespace EventStoreTests.Compliance;

/// <summary>
/// jasperfx#1553: a compliance fact waiting on a registered shard must also see that shard when a tenant-partitioned store
/// runs it once per tenant (<c>Name:All:tenant</c>), or the fact can never pass there.
/// </summary>
public class ComplianceShardNamesTests
{
    private static readonly ShardName theShard = new("ComplianceSubscription");

    [Fact]
    public void the_store_wide_shard_is_the_shard()
    {
        ComplianceShardNames.RunsAs(theShard.Identity, theShard).ShouldBeTrue();
    }

    [Fact]
    public void a_tenant_partition_of_the_shard_is_the_shard()
    {
        ComplianceShardNames.RunsAs("ComplianceSubscription:All:tenant1", theShard).ShouldBeTrue();
    }

    [Fact]
    public void a_tenant_partition_of_a_versioned_shard_is_the_shard()
    {
        var versioned = new ShardName("Trip", ShardName.All, 2);

        ComplianceShardNames.RunsAs("Trip:V2:All:tenant1", versioned).ShouldBeTrue();
        ComplianceShardNames.RunsAs("Trip:All:tenant1", versioned).ShouldBeFalse();
    }

    [Theory]
    [InlineData("ComplianceSubscriptionTwo:All")]
    [InlineData("ComplianceSubscriptionTwo:All:tenant1")]
    [InlineData("ComplianceSubscription:Other")]
    [InlineData("ComplianceSubscription:Other:tenant1")]
    [InlineData("HighWaterMark")]
    [InlineData("HighWaterMark:tenant1")]
    [InlineData("")]
    public void another_shard_is_not_the_shard(string observed)
    {
        ComplianceShardNames.RunsAs(observed, theShard).ShouldBeFalse();
    }

    [Fact]
    public void one_tenants_shard_is_not_another_tenants()
    {
        var tenantOne = theShard.ForTenant("tenant1");

        ComplianceShardNames.RunsAs("ComplianceSubscription:All:tenant1", tenantOne).ShouldBeTrue();
        ComplianceShardNames.RunsAs("ComplianceSubscription:All:tenant2", tenantOne).ShouldBeFalse();
        ComplianceShardNames.RunsAs("ComplianceSubscription:All", tenantOne).ShouldBeFalse();
    }
}
