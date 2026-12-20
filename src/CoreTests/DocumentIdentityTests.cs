using JasperFx;
using JasperFx.Core.Reflection;
using Shouldly;

namespace CoreTests;

public class DocumentIdentityTests
{
    [Fact]
    public void valid_id_types_are_the_canonical_four_and_dateonly()
    {
        DocumentIdentity.ValidIdTypes.ShouldBe([typeof(int), typeof(Guid), typeof(long), typeof(string), typeof(DateOnly)]);
    }

    // jasperfx#1453 phase 2: DateOnly document ids, and one invariant text form for every id

    [Fact]
    public void resolves_a_dateonly_id()
    {
        DocumentIdentity.FindIdMember(typeof(DailyTotal))!.Name.ShouldBe("Id");
    }

    [Fact]
    public void resolves_a_dateonly_wrapper_id_through_the_strong_typed_rule()
    {
        DocumentIdentity.FindIdMember(typeof(DayLedger), t => StrongTypedIdResolver.IsSupportedIdType(t))!.Name
            .ShouldBe("Id");
        StrongTypedIdResolver.StoredTypeFor(typeof(LedgerDay)).ShouldBe(typeof(DateOnly));
    }

    public static TheoryData<object, string> CanonicalIds() => new()
    {
        { new DateOnly(2026, 12, 17), "2026-12-17" },
        { new LedgerDay(new DateOnly(2026, 2, 1)), "2026-02-01" },
        { Guid.Parse("0A1B2C3D-4E5F-6071-8293-A4B5C6D7E8F9"), "0a1b2c3d-4e5f-6071-8293-a4b5c6d7e8f9" },
        { -42, "-42" },
        { -42L, "-42" },
        { "order-1", "order-1" },
        { new OrderNumber(7), "7" }
    };

    [Theory]
    [MemberData(nameof(CanonicalIds))]
    public void every_id_has_one_invariant_text_form_that_round_trips(object id, string text)
    {
        foreach (var culture in new[] { "de-DE", "ar-SA", "th-TH", "fa-IR" })
        {
            under(culture, () => DocumentIdentity.FormatId(id)).ShouldBe(text);
            under(culture, () => DocumentIdentity.ParseId(text, id.GetType())).ShouldBe(id);
        }
    }

    [Theory]
    [InlineData("12/01/2026")]
    [InlineData("2026-12-01T00:00:00")]
    [InlineData("01.12.2026")]
    public void only_the_canonical_date_text_is_a_dateonly_id(string text)
    {
        DocumentIdentity.TryParseId(text, typeof(DateOnly), out _).ShouldBeFalse();
        DocumentIdentity.TryParseId(text, typeof(LedgerDay), out _).ShouldBeFalse();
        Should.Throw<FormatException>(() => DocumentIdentity.ParseId(text, typeof(DateOnly))).Message
            .ShouldContain("yyyy-MM-dd");
    }

    [Fact]
    public void a_nullable_id_type_parses_as_its_underlying_type()
    {
        DocumentIdentity.ParseId("2026-12-17", typeof(DateOnly?)).ShouldBe(new DateOnly(2026, 12, 17));
    }

    [Fact]
    public void a_type_that_is_not_an_identity_is_refused()
    {
        Should.Throw<ArgumentOutOfRangeException>(() => DocumentIdentity.ParseId("2026-12-17", typeof(DateTime)));
        DocumentIdentity.TryParseId("1.5", typeof(decimal), out _).ShouldBeFalse();
    }

    private static T under<T>(string cultureName, Func<T> action)
    {
        var (culture, uiCulture) = (System.Globalization.CultureInfo.CurrentCulture, System.Globalization.CultureInfo.CurrentUICulture);
        System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.CurrentUICulture =
            new System.Globalization.CultureInfo(cultureName);
        try
        {
            return action();
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = culture;
            System.Globalization.CultureInfo.CurrentUICulture = uiCulture;
        }
    }

    public readonly record struct LedgerDay(DateOnly Value);

    public readonly record struct OrderNumber(int Value);

    private sealed class DailyTotal
    {
        public DateOnly Id { get; set; }
        public decimal Amount { get; set; }
    }

    private sealed class DayLedger
    {
        public LedgerDay Id { get; set; }
    }

    [Fact]
    public void resolves_conventional_id_property()
    {
        DocumentIdentity.FindIdMember(typeof(ConventionalId))!.Name.ShouldBe("Id");
    }

    [Fact]
    public void resolves_id_case_insensitively()
    {
        DocumentIdentity.FindIdMember(typeof(LowercaseId))!.Name.ShouldBe("id");
    }

    [Fact]
    public void identity_attribute_takes_priority_over_conventional_id()
    {
        DocumentIdentity.FindIdMember(typeof(AttributedNonId))!.Name.ShouldBe("Code");
    }

    [Fact]
    public void supports_fields_not_just_properties()
    {
        // Polecat was property-only; the lifted helper returns MemberInfo and finds fields too.
        DocumentIdentity.FindIdMember(typeof(FieldId))!.Name.ShouldBe("Id");
    }

    [Fact]
    public void ignores_id_of_a_non_valid_type()
    {
        // A DateTime "Id" is not one of the canonical valid id types.
        DocumentIdentity.FindIdMember(typeof(WrongTypeId)).ShouldBeNull();
    }

    [Fact]
    public void returns_null_when_no_identity_member()
    {
        DocumentIdentity.FindIdMember(typeof(NoId)).ShouldBeNull();
    }

    [Fact]
    public void predicate_overload_lets_a_store_widen_the_valid_types()
    {
        // The default predicate rejects a DateTime Id; a store-supplied predicate can accept it.
        // This is the seam stores use for strong-typed-id support without provider side effects here.
        DocumentIdentity.FindIdMember(typeof(WrongTypeId), t => t == typeof(DateTime))!.Name.ShouldBe("Id");
    }

    private sealed class ConventionalId
    {
        public Guid Id { get; set; }
    }

    private sealed class LowercaseId
    {
        public string id { get; set; } = "";
    }

    private sealed class AttributedNonId
    {
        [Identity] public string Code { get; set; } = "";
        public Guid Id { get; set; }
    }

    private sealed class FieldId
    {
#pragma warning disable CS0649
        public long Id;
#pragma warning restore CS0649
    }

    private sealed class WrongTypeId
    {
        public DateTime Id { get; set; }
    }

    private sealed class NoId
    {
        public string Name { get; set; } = "";
    }
}
