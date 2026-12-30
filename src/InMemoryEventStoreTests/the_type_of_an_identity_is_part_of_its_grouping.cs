using JasperFx.Events.Aggregation;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections.Definitions;
using Shouldly;

namespace InMemoryEventStoreTests;

public record ItRated(ItFilm Film);

/// <summary>Stands for a member whose type changes: the rules read the same and give different identities.</summary>
public readonly record struct ItFilm(Guid Value)
{
    public static implicit operator Guid(ItFilm film) => film.Value;
    public static implicit operator string(ItFilm film) => film.Value.ToString();
}

public readonly record struct ItGuidId(Guid Value);

/// <summary>
/// jasperfx#1571: the rows of a slice index hold identities, so an index with identities of another type is of no use,
/// also when the text of the projection is the same.
/// </summary>
public class the_type_of_an_identity_is_part_of_its_grouping
{
    // The full name of the class is part of the text, and these are two classes only because it is one test
    private static string groupingOf(ProjectionDefinition definition)
        => GroupingCode.TextOf(definition).Replace("IdentityTypes.Before", "IdentityTypes.After");

    [Fact]
    public void the_same_text_with_another_identity_type_is_another_grouping()
    {
        var before = new IdentityTypes.Before.ItRatingProjection();
        var after = new IdentityTypes.After.ItRatingProjection();
        before.AssembleAndAssertValidity();
        after.AssembleAndAssertValidity();

        groupingOf(after.DescribeGrouping()).ShouldNotBe(groupingOf(before.DescribeGrouping()));
        after.DescribeGrouping().Code.ShouldBe(ProjectionCodeVisibility.Visible);
    }

    // A strong-typed id can go on under its name with another value inside
    [Fact]
    public void the_type_inside_a_strong_typed_id_counts_as_well()
    {
        GroupingCode.IdentityOf(typeof(ItGuidId)).ShouldEndWith("ItGuidId of System.Guid");
        GroupingCode.IdentityOf(typeof(Guid)).ShouldBe("System.Guid");
    }
}
