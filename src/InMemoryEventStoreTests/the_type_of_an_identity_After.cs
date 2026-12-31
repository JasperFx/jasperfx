using JasperFx.Events.InMemory.Projections;
using ItFilmId = System.String;

// After, for the_type_of_an_identity_is_part_of_its_grouping. The projections in both files have the same text.
namespace InMemoryEventStoreTests.IdentityTypes.After;

public class ItRating
{
    public string Id { get; set; } = "";
    public int Count { get; set; }
}

public partial class ItRatingProjection : MultiStreamProjection<ItRating, ItFilmId>
{
    public ItRatingProjection() => Identity<ItRated>(x => x.Film);

    public void Apply(ItRated e, ItRating rating) => rating.Count++;
}
