using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading.Tasks;
using JasperFx.Events.Documents;
using Shouldly;
using Xunit;

namespace JasperFx.Events.ComplianceTests;

/// <summary>
/// <see cref="IPatchExpression{T}" />: every operation Marten, Polecat and Fisher all implement, by id and by filter,
/// read back through a fresh load (jasperfx#1474).
/// </summary>
/// <remarks>
/// <para>
/// Ported from Marten's <c>PatchingTests.Patching.patching_api</c>, whose counterparts are Polecat's
/// <c>Polecat.DocumentDbTests.Patching.patching_api</c> and Fisher's <c>Fisher.Tests.Documents.patching_documents</c>.
/// Each fact names its source. The assertions are Marten's; the setup goes through the fixture's
/// <see cref="DocumentStorageComplianceFixture.Patch{T}" /> and <see cref="DocumentStorageComplianceFixture.PatchWhere{T}" />.
/// A few Fisher facts are added where they pin an edge Marten's file does not (absent members, out-of-range insert
/// positions, the unit of work). The empty-patch facts are marten#6361 and polecat#1242.
/// </para>
/// <para>
/// <b>Left in the stores:</b> the duplicated-column facts (<c>bug_611_*</c>, <c>duplicated_fields_only_update_*</c>) read
/// columns and captured SQL; the method-call refusal asserts a store-specific exception; the patch inside an inline
/// projection is a Marten projection API; and the raw-SQL <c>WhereFragment</c> filters are replaced by LINQ filters.
/// </para>
/// <para>
/// Floating-point increments compare within a tolerance. Marten's facts compare <c>13.6</c> exactly, which holds on
/// PostgreSQL's numeric arithmetic and not necessarily on a store that adds IEEE doubles.
/// </para>
/// </remarks>
[RequiresCapability("SupportsPatching")]
public abstract partial class PatchingCompliance<TFixture> : DocumentStorageComplianceSuite<TFixture>
    where TFixture : DocumentStorageComplianceFixture, new()
{
    private static readonly Action<DocumentComplianceConfig> _configuration = config =>
    {
        config.SchemaName = "compliance_patching";
        config.AddDocumentType<CompliancePatchTarget>();
        config.AddDocumentType<ComplianceWidget>();
        config.AddDocumentType<ComplianceShipment>();
        config.UseOptimisticConcurrency<ComplianceShipment>();
        config.AddDocumentType<ComplianceArchivable>();
        config.SoftDeleted<ComplianceArchivable>();
    };

    protected override Action<DocumentComplianceConfig> Configuration => _configuration;

    public override async ValueTask InitializeAsync()
    {
        await theFixture.InitializeAsync().ConfigureAwait(false);

        // A store that does not patch skips every fact, so it is not asked to build this schema either
        if (!theFixture.SupportsPatching)
        {
            return;
        }

        await theFixture.ConfigureAsync(Configuration).ConfigureAwait(false);
        await theFixture.CleanDocumentDataAsync().ConfigureAwait(false);
    }

    private void skipUnlessPatching()
        => Assert.SkipUnless(theFixture.SupportsPatching, "This store does not implement patching (jasperfx#1474).");

    private void skipUnlessElementPredicates()
    {
        skipUnlessPatching();
        Assert.SkipUnless(theFixture.SupportsPatchingByElementPredicate,
            "This store does not translate the element-predicate patch overloads (jasperfx#1474).");
    }

    private string stored(string memberName) => theFixture.StoredMemberName(memberName);

    private IPatchExpression<CompliancePatchTarget> patch(IDocumentSessionOperations session, Guid id)
        => theFixture.Patch<CompliancePatchTarget>(session, id);

    /// <summary>One patch of one target, committed in its own session.</summary>
    private async Task patchAsync(Guid id, Action<IPatchExpression<CompliancePatchTarget>> configure)
    {
        await using var session = LightweightSession();
        configure(patch(session, id));
        await session.SaveChangesAsync(Cancellation);
    }

    private async Task<CompliancePatchTarget> loadAsync(Guid id)
    {
        await using var query = QuerySession();
        return (await query.LoadAsync<CompliancePatchTarget>(id, Cancellation)).ShouldNotBeNull();
    }

    private static IEnumerable<T> exceptFirst<T>(IEnumerable<T> values, T item)
    {
        var encountered = false;
        foreach (var value in values)
        {
            if (!encountered && Equals(value, item))
            {
                encountered = true;
                continue;
            }

            yield return value;
        }
    }

    // ------------------------------------------------------------ Set

    // Marten and Polecat patching_api.set_an_immediate_property_by_id
    [Fact]
    public async Task set_an_immediate_property_by_id()
    {
        skipUnlessPatching();
        var target = CompliancePatchTarget.Random(true);
        target.Number = 5;
        await PersistAsync(target);

        await patchAsync(target.Id, p => p.Set(x => x.Number, 10));

        (await loadAsync(target.Id)).Number.ShouldBe(10);
    }

    // Marten and Polecat patching_api.set_a_deep_property_by_id
    [Fact]
    public async Task set_a_deep_property_by_id()
    {
        skipUnlessPatching();
        var target = CompliancePatchTarget.Random(true);
        target.Inner!.Number = 5;
        await PersistAsync(target);

        await patchAsync(target.Id, p => p.Set(x => x.Inner!.Number, 10));

        (await loadAsync(target.Id)).Inner!.Number.ShouldBe(10);
    }

    // Marten and Polecat patching_api.set_an_immediate_property_by_where_clause
    [Fact]
    public async Task set_an_immediate_property_by_where_clause()
    {
        skipUnlessPatching();
        var target1 = new CompliancePatchTarget { Id = Guid.NewGuid(), Color = "Blue", Number = 1 };
        var target2 = new CompliancePatchTarget { Id = Guid.NewGuid(), Color = "Blue", Number = 1 };
        var target3 = new CompliancePatchTarget { Id = Guid.NewGuid(), Color = "Blue", Number = 1 };
        var target4 = new CompliancePatchTarget { Id = Guid.NewGuid(), Color = "Green", Number = 1 };
        var target5 = new CompliancePatchTarget { Id = Guid.NewGuid(), Color = "Green", Number = 1 };
        var target6 = new CompliancePatchTarget { Id = Guid.NewGuid(), Color = "Red", Number = 1 };
        await PersistAsync(target1, target2, target3, target4, target5, target6);

        await using (var session = LightweightSession())
        {
            theFixture.PatchWhere<CompliancePatchTarget>(session, x => x.Color == "Blue").Set(x => x.Number, 2);
            await session.SaveChangesAsync(Cancellation);
        }

        (await loadAsync(target1.Id)).Number.ShouldBe(2);
        (await loadAsync(target2.Id)).Number.ShouldBe(2);
        (await loadAsync(target3.Id)).Number.ShouldBe(2);

        (await loadAsync(target4.Id)).Number.ShouldBe(1);
        (await loadAsync(target5.Id)).Number.ShouldBe(1);
        (await loadAsync(target6.Id)).Number.ShouldBe(1);
    }

    // Polecat patching_api.set_a_string_property_by_name; Marten's initialise_a_new_property_by_expression is the
    // same Set(name, value) over a filter, asserted there through raw SQL
    [Fact]
    public async Task set_a_property_by_name()
    {
        skipUnlessPatching();
        var targets = new[] { CompliancePatchTarget.Random(), CompliancePatchTarget.Random(), CompliancePatchTarget.Random() };
        foreach (var target in targets) target.StringField = null;
        await PersistAsync(targets);

        await using (var session = LightweightSession())
        {
            theFixture.PatchWhere<CompliancePatchTarget>(session, x => x.Color == "Blue")
                .Set(stored(nameof(CompliancePatchTarget.StringField)), "initialised");
            await session.SaveChangesAsync(Cancellation);
        }

        foreach (var target in targets)
        {
            (await loadAsync(target.Id)).StringField.ShouldBe("initialised");
        }
    }

    // Polecat patching_api.set_nested_property_by_name_and_parent; Fisher set_and_delete_relative_to_a_parent
    [Fact]
    public async Task set_a_nested_property_by_name_and_parent()
    {
        skipUnlessPatching();
        var target = CompliancePatchTarget.Random(true);
        await PersistAsync(target);

        await patchAsync(target.Id,
            p => p.Set(stored(nameof(CompliancePatchInner.String)), x => x.Inner, "nested by name"));

        var loaded = await loadAsync(target.Id);
        loaded.Inner!.String.ShouldBe("nested by name");
        loaded.String.ShouldBe(target.String);
    }

    // ------------------------------------------------------------ Duplicate

    // Marten patching_api.duplicate_to_new_field; Polecat duplicate_primitive_element_to_new_field
    [Fact]
    public async Task duplicate_to_new_field()
    {
        skipUnlessPatching();
        var target = CompliancePatchTarget.Random();
        target.AnotherString = null;
        await PersistAsync(target);

        await patchAsync(target.Id, p => p.Duplicate(t => t.String, t => t.AnotherString));

        (await loadAsync(target.Id)).AnotherString.ShouldBe(target.String);
    }

    // Marten patching_api.duplicate_to_multiple_new_fields; Polecat duplicate_primitive_element_to_multiple_fields;
    // Fisher duplicate_copies_the_stored_value_to_every_destination
    [Fact]
    public async Task duplicate_to_multiple_new_fields()
    {
        skipUnlessPatching();
        var target = CompliancePatchTarget.Random();
        target.StringField = null;
        target.Inner = null;
        await PersistAsync(target);

        await patchAsync(target.Id, p => p.Duplicate(t => t.String,
            t => t.StringField,
            t => t.Inner!.String,
            t => t.Inner!.AnotherString));

        var result = await loadAsync(target.Id);
        result.StringField.ShouldBe(target.String);
        result.Inner.ShouldNotBeNull();
        result.Inner.String.ShouldBe(target.String);
        result.Inner.AnotherString.ShouldBe(target.String);
    }

    // ------------------------------------------------------------ Increment

    // Marten and Polecat patching_api.increment_for_int
    [Fact]
    public async Task increment_for_int()
    {
        skipUnlessPatching();
        var target = CompliancePatchTarget.Random();
        target.Number = 6;
        await PersistAsync(target);

        await patchAsync(target.Id, p => p.Increment(x => x.Number));

        (await loadAsync(target.Id)).Number.ShouldBe(7);
    }

    // Marten and Polecat patching_api.increment_for_int_with_explicit_increment
    [Fact]
    public async Task increment_for_int_with_explicit_increment()
    {
        skipUnlessPatching();
        var target = CompliancePatchTarget.Random();
        target.Number = 6;
        await PersistAsync(target);

        await patchAsync(target.Id, p => p.Increment(x => x.Number, 3));

        (await loadAsync(target.Id)).Number.ShouldBe(9);
    }

    // Marten and Polecat patching_api.increment_for_long
    [Fact]
    public async Task increment_for_long()
    {
        skipUnlessPatching();
        var target = CompliancePatchTarget.Random();
        target.Long = 13;
        await PersistAsync(target);

        await patchAsync(target.Id, p => p.Increment(x => x.Long));

        (await loadAsync(target.Id)).Long.ShouldBe(14);
    }

    // Marten and Polecat patching_api.increment_for_double
    [Fact]
    public async Task increment_for_double()
    {
        skipUnlessPatching();
        var target = CompliancePatchTarget.Random();
        target.Double = 11.2;
        await PersistAsync(target);

        await patchAsync(target.Id, p => p.Increment(x => x.Double, 2.4));

        (await loadAsync(target.Id)).Double.ShouldBe(13.6, 0.000001);
    }

    // Marten and Polecat patching_api.increment_for_float; Fisher increment_a_float
    [Fact]
    public async Task increment_for_float()
    {
        skipUnlessPatching();
        var target = CompliancePatchTarget.Random();
        target.Float = 11.2F;
        await PersistAsync(target);

        await patchAsync(target.Id, p => p.Increment(x => x.Float, 2.4F));

        (await loadAsync(target.Id)).Float.ShouldBe(13.6F, 0.0001F);
    }

    /// <remarks>
    /// Marten's version stores and patches in ONE session, so the patch has to be ordered after the insert it
    /// depends on; that ordering is part of what is pinned.
    /// </remarks>
    // Marten and Polecat patching_api.increment_for_decimal
    [Fact]
    public async Task increment_for_decimal()
    {
        skipUnlessPatching();
        var target = CompliancePatchTarget.Random();
        target.Decimal = 11.2m;

        await using (var session = LightweightSession())
        {
            session.Store(target);
            patch(session, target.Id).Increment(x => x.Decimal, 2.4m);
            await session.SaveChangesAsync(Cancellation);
        }

        (await loadAsync(target.Id)).Decimal.ShouldBe(13.6m);
    }

    public static TheoryData<string> DictionaryKeyShapes() =>
    [
        "string constant", "local variable", "const field", "method call", "member access", "interpolation",
        "substring"
    ];

    private const string DictionaryKey = "whatever";

    private static Expression<Func<CompliancePatchTarget, int>> dictionaryKeyExpression(string shape, Guid guid)
    {
        var local = "whatever";
        var holder = new { Key = "whatever" };

        return shape switch
        {
            "string constant" => x => x.NumberByKey["whatever"],
            "local variable" => x => x.NumberByKey[local],
            "const field" => x => x.NumberByKey[DictionaryKey],
            "method call" => x => x.NumberByKey[guid.ToString()],
            "member access" => x => x.NumberByKey[holder.Key],
            "interpolation" => x => x.NumberByKey[$"what{"ever"}"],
            "substring" => x => x.NumberByKey["whatever_suffix".Substring(0, 8)],
            _ => throw new ArgumentOutOfRangeException(nameof(shape))
        };
    }

    /// <remarks>
    /// Every way a dictionary key can be written in the expression has to evaluate to the same stored key.
    /// </remarks>
    // Marten patching_api.increment_for_int_from_dictionary (the DictionaryKeyTestCases theory); Polecat
    // increment_for_int_from_dictionary
    [Theory]
    [MemberData(nameof(DictionaryKeyShapes))]
    public async Task increment_for_int_from_dictionary(string shape)
    {
        skipUnlessPatching();
        var guid = Guid.NewGuid();
        var key = shape == "method call" ? guid.ToString() : "whatever";

        var target = CompliancePatchTarget.Random();
        target.NumberByKey[key] = 6;
        await PersistAsync(target);

        await patchAsync(target.Id, p => p.Increment(dictionaryKeyExpression(shape, guid)));

        (await loadAsync(target.Id)).NumberByKey[key].ShouldBe(7);
    }

    // Marten patching_api.increment_for_int_from_dictionary_with_guid_key
    [Fact]
    public async Task increment_for_int_from_dictionary_with_guid_key()
    {
        skipUnlessPatching();
        var target = CompliancePatchTarget.Random();
        var guidKey = Guid.NewGuid();
        target.NumberByGuidKey[guidKey] = 6;
        await PersistAsync(target);

        await patchAsync(target.Id, p => p.Increment(x => x.NumberByGuidKey[guidKey]));

        (await loadAsync(target.Id)).NumberByGuidKey[guidKey].ShouldBe(7);
    }

    // Marten and Polecat patching_api.increment_for_int_with_explicit_increment_from_dictionary
    [Fact]
    public async Task increment_for_int_with_explicit_increment_from_dictionary()
    {
        skipUnlessPatching();
        var target = CompliancePatchTarget.Random();
        target.NumberByKey["whatever"] = 6;
        await PersistAsync(target);

        await patchAsync(target.Id, p => p.Increment(x => x.NumberByKey["whatever"], 3));

        (await loadAsync(target.Id)).NumberByKey["whatever"].ShouldBe(9);
    }

    // Marten and Polecat patching_api.increment_for_long_from_dictionary
    [Fact]
    public async Task increment_for_long_from_dictionary()
    {
        skipUnlessPatching();
        var target = CompliancePatchTarget.Random();
        target.LongByKey["whatever"] = 13;
        await PersistAsync(target);

        await patchAsync(target.Id, p => p.Increment(x => x.LongByKey["whatever"]));

        (await loadAsync(target.Id)).LongByKey["whatever"].ShouldBe(14);
    }

    // Marten and Polecat patching_api.increment_for_double_from_dictionary
    [Fact]
    public async Task increment_for_double_from_dictionary()
    {
        skipUnlessPatching();
        var target = CompliancePatchTarget.Random();
        target.DoubleByKey["whatever"] = 11.2;
        await PersistAsync(target);

        await patchAsync(target.Id, p => p.Increment(x => x.DoubleByKey["whatever"], 2.4));

        (await loadAsync(target.Id)).DoubleByKey["whatever"].ShouldBe(13.6, 0.000001);
    }

    // Marten and Polecat patching_api.increment_for_float_from_dictionary
    [Fact]
    public async Task increment_for_float_from_dictionary()
    {
        skipUnlessPatching();
        var target = CompliancePatchTarget.Random();
        target.FloatByKey["whatever"] = 11.2F;
        await PersistAsync(target);

        await patchAsync(target.Id, p => p.Increment(x => x.FloatByKey["whatever"], 2.4F));

        (await loadAsync(target.Id)).FloatByKey["whatever"].ShouldBe(13.6F, 0.0001F);
    }

    // Marten and Polecat patching_api.increment_for_decimal_from_dictionary
    [Fact]
    public async Task increment_for_decimal_from_dictionary()
    {
        skipUnlessPatching();
        var target = CompliancePatchTarget.Random();
        target.DecimalByKey["whatever"] = 11.2m;

        await using (var session = LightweightSession())
        {
            session.Store(target);
            patch(session, target.Id).Increment(x => x.DecimalByKey["whatever"], 2.4m);
            await session.SaveChangesAsync(Cancellation);
        }

        (await loadAsync(target.Id)).DecimalByKey["whatever"].ShouldBe(13.6m);
    }

    // ------------------------------------------------------------ Append

    // Marten and Polecat patching_api.append_to_a_primitive_array
    [Fact]
    public async Task append_to_a_primitive_array()
    {
        skipUnlessPatching();
        var target = CompliancePatchTarget.Random();
        target.NumberArray = [1, 2, 3];
        await PersistAsync(target);

        await patchAsync(target.Id, p => p.Append(x => x.NumberArray, 4));

        (await loadAsync(target.Id)).NumberArray.ShouldBe([1, 2, 3, 4]);
    }

    // Marten and Polecat patching_api.append_if_not_exists_to_a_primitive_array
    [Fact]
    public async Task append_if_not_exists_to_a_primitive_array()
    {
        skipUnlessPatching();
        var target = CompliancePatchTarget.Random();
        target.NumberArray = [1, 2, 3];
        await PersistAsync(target);

        await patchAsync(target.Id, p => p.AppendIfNotExists(x => x.NumberArray, 3));
        (await loadAsync(target.Id)).NumberArray.ShouldBe([1, 2, 3]);

        await patchAsync(target.Id, p => p.AppendIfNotExists(x => x.NumberArray, 4));
        (await loadAsync(target.Id)).NumberArray.ShouldBe([1, 2, 3, 4]);
    }

    // Fisher patching_documents.append_to_an_empty_array
    [Fact]
    public async Task append_to_an_empty_array()
    {
        skipUnlessPatching();
        var target = CompliancePatchTarget.Random();
        target.Words = [];
        await PersistAsync(target);

        await patchAsync(target.Id, p => p.Append(x => x.Words, "first"));

        (await loadAsync(target.Id)).Words.ShouldBe(["first"]);
    }

    // Marten and Polecat patching_api.append_complex_element
    [Fact]
    public async Task append_complex_element()
    {
        skipUnlessPatching();
        var target = CompliancePatchTarget.Random(true);
        var initialCount = target.Children.Length;
        var child = CompliancePatchChild.Random();
        await PersistAsync(target);

        await patchAsync(target.Id, p => p.Append(x => x.Children, child));

        var loaded = await loadAsync(target.Id);
        loaded.Children.Length.ShouldBe(initialCount + 1);
        loaded.Children.Last().Id.ShouldBe(child.Id);
    }

    // Marten and Polecat patching_api.append_complex_element_key_value
    [Fact]
    public async Task append_complex_element_key_value()
    {
        skipUnlessPatching();
        var target = CompliancePatchTarget.Random(true);
        var initialCount = target.ChildrenDictionary.Count;
        var child = CompliancePatchChild.Random();
        await PersistAsync(target);

        await patchAsync(target.Id, p => p.Append(x => x.ChildrenDictionary, "whatever", child));

        var loaded = await loadAsync(target.Id);
        loaded.ChildrenDictionary.Count.ShouldBe(initialCount + 1);
        loaded.ChildrenDictionary.ShouldContainKey("whatever");
        loaded.ChildrenDictionary["whatever"].Id.ShouldBe(child.Id);
    }

    // Marten and Polecat patching_api.append_if_not_exists_complex_element
    [Fact]
    public async Task append_if_not_exists_complex_element()
    {
        skipUnlessPatching();
        var target = CompliancePatchTarget.Random(true);
        var initialCount = target.Children.Length;
        var child = CompliancePatchChild.Random();
        var child2 = CompliancePatchChild.Random();
        await PersistAsync(target);

        await patchAsync(target.Id, p => p.Append(x => x.Children, child));
        await patchAsync(target.Id, p => p.AppendIfNotExists(x => x.Children, child));

        var loaded = await loadAsync(target.Id);
        loaded.Children.Length.ShouldBe(initialCount + 1);
        loaded.Children.Last().Id.ShouldBe(child.Id);

        await patchAsync(target.Id, p => p.AppendIfNotExists(x => x.Children, child2));

        loaded = await loadAsync(target.Id);
        loaded.Children.Length.ShouldBe(initialCount + 2);
        loaded.Children.Last().Id.ShouldBe(child2.Id);
    }

    // Marten and Polecat patching_api.append_if_not_exists_complex_element_key_value
    [Fact]
    public async Task append_if_not_exists_complex_element_key_value()
    {
        skipUnlessPatching();
        var target = CompliancePatchTarget.Random(true);
        var initialCount = target.ChildrenDictionary.Count;
        var child = CompliancePatchChild.Random();
        var child2 = CompliancePatchChild.Random();
        await PersistAsync(target);

        await patchAsync(target.Id, p => p.Append(x => x.ChildrenDictionary, "value1", child));
        await patchAsync(target.Id, p => p.AppendIfNotExists(x => x.ChildrenDictionary, "value1", child));

        var loaded = await loadAsync(target.Id);
        loaded.ChildrenDictionary.Count.ShouldBe(initialCount + 1);
        loaded.ChildrenDictionary.ShouldContainKey("value1");

        await patchAsync(target.Id, p => p.AppendIfNotExists(x => x.ChildrenDictionary, "value2", child2));

        loaded = await loadAsync(target.Id);
        loaded.ChildrenDictionary.Count.ShouldBe(initialCount + 2);
        loaded.ChildrenDictionary["value2"].Id.ShouldBe(child2.Id);
    }

    // Marten patching_api.append_if_not_exists_complex_element_by_predicate
    [Fact]
    public async Task append_if_not_exists_complex_element_by_predicate()
    {
        skipUnlessElementPredicates();
        var target = CompliancePatchTarget.Random(true);
        var initialCount = target.Children.Length;
        var child = CompliancePatchChild.Random();
        var child2 = CompliancePatchChild.Random();
        await PersistAsync(target);

        await patchAsync(target.Id, p => p.Append(x => x.Children, child));
        await patchAsync(target.Id, p => p.AppendIfNotExists(x => x.Children, child, x => x.Id == child.Id));

        var loaded = await loadAsync(target.Id);
        loaded.Children.Length.ShouldBe(initialCount + 1);
        loaded.Children.Last().Id.ShouldBe(child.Id);

        await patchAsync(target.Id, p => p.AppendIfNotExists(x => x.Children, child2, x => x.Id == child2.Id));

        loaded = await loadAsync(target.Id);
        loaded.Children.Length.ShouldBe(initialCount + 2);
        loaded.Children.Last().Id.ShouldBe(child2.Id);
    }

    // ------------------------------------------------------------ Insert

    /// <remarks>
    /// Marten calls this <c>insert_first_to_a_primitive_array</c>, but with no index the element goes to the END on
    /// every store; Fisher's name says so (fisher#465).
    /// </remarks>
    // Marten patching_api.insert_first_to_a_primitive_array; Polecat insert_to_a_primitive_array; Fisher
    // insert_with_no_index_appends
    [Fact]
    public async Task insert_with_no_index_appends()
    {
        skipUnlessPatching();
        var target = CompliancePatchTarget.Random();
        target.NumberArray = [1, 2, 3];
        await PersistAsync(target);

        await patchAsync(target.Id, p => p.Insert(x => x.NumberArray, 4));

        (await loadAsync(target.Id)).NumberArray.ShouldBe([1, 2, 3, 4]);
    }

    // Marten and Polecat patching_api.insert_if_not_exists_last_to_a_primitive_array
    [Fact]
    public async Task insert_if_not_exists_last_to_a_primitive_array()
    {
        skipUnlessPatching();
        var target = CompliancePatchTarget.Random();
        target.NumberArray = [1, 2, 3];
        await PersistAsync(target);

        await patchAsync(target.Id, p => p.InsertIfNotExists(x => x.NumberArray, 1));
        (await loadAsync(target.Id)).NumberArray.ShouldBe([1, 2, 3]);

        await patchAsync(target.Id, p => p.InsertIfNotExists(x => x.NumberArray, 4));
        (await loadAsync(target.Id)).NumberArray.ShouldBe([1, 2, 3, 4]);
    }

    // Marten patching_api.insert_first_to_a_primitive_array_at_a_certain_position; Polecat
    // insert_to_a_primitive_array_at_a_certain_position
    [Fact]
    public async Task insert_to_a_primitive_array_at_a_certain_position()
    {
        skipUnlessPatching();
        var target = CompliancePatchTarget.Random();
        target.NumberArray = [1, 2, 3];
        await PersistAsync(target);

        await patchAsync(target.Id, p => p.Insert(x => x.NumberArray, 4, 2));

        (await loadAsync(target.Id)).NumberArray.ShouldBe([1, 2, 4, 3]);
    }

    // Marten patching_api.insert_if_not_exists_first_to_a_primitive_array_at_a_certain_position; Polecat
    // insert_if_not_exists_at_a_certain_position
    [Fact]
    public async Task insert_if_not_exists_at_a_certain_position()
    {
        skipUnlessPatching();
        var target = CompliancePatchTarget.Random();
        target.NumberArray = [1, 2, 3];
        await PersistAsync(target);

        await patchAsync(target.Id, p => p.InsertIfNotExists(x => x.NumberArray, 3, 2));
        (await loadAsync(target.Id)).NumberArray.ShouldBe([1, 2, 3]);

        await patchAsync(target.Id, p => p.InsertIfNotExists(x => x.NumberArray, 4, 2));
        (await loadAsync(target.Id)).NumberArray.ShouldBe([1, 2, 4, 3]);
    }

    // Fisher patching_documents.insert_at_the_front_the_middle_and_the_end
    [Fact]
    public async Task insert_at_the_front_the_middle_and_the_end()
    {
        skipUnlessPatching();
        var target = CompliancePatchTarget.Random();
        target.Words = ["dun", "olive"];
        await PersistAsync(target);

        await patchAsync(target.Id, p => p.Insert(x => x.Words, "first", 0));
        (await loadAsync(target.Id)).Words.ShouldBe(["first", "dun", "olive"]);

        await patchAsync(target.Id, p => p.Insert(x => x.Words, "middle", 2));
        (await loadAsync(target.Id)).Words.ShouldBe(["first", "dun", "middle", "olive"]);

        await patchAsync(target.Id, p => p.Insert(x => x.Words, "last", 4));
        (await loadAsync(target.Id)).Words.ShouldBe(["first", "dun", "middle", "olive", "last"]);
    }

    /// <remarks>A patch does not read the document, so there is no length to check: past the end appends.</remarks>
    // Fisher patching_documents.insert_past_the_end_appends
    [Fact]
    public async Task insert_past_the_end_appends()
    {
        skipUnlessPatching();
        var target = CompliancePatchTarget.Random();
        target.Words = ["dun", "olive"];
        await PersistAsync(target);

        await patchAsync(target.Id, p => p.Insert(x => x.Words, "way out", 99));

        (await loadAsync(target.Id)).Words.ShouldBe(["dun", "olive", "way out"]);
    }

    // Fisher patching_documents.insert_into_an_empty_array
    [Fact]
    public async Task insert_into_an_empty_array()
    {
        skipUnlessPatching();
        var target = CompliancePatchTarget.Random();
        target.Words = [];
        await PersistAsync(target);

        await patchAsync(target.Id, p => p.Insert(x => x.Words, "only", 3));

        (await loadAsync(target.Id)).Words.ShouldBe(["only"]);
    }

    // Fisher patching_documents.insert_into_an_absent_member
    [Fact]
    public async Task insert_into_an_absent_member()
    {
        skipUnlessPatching();
        var target = CompliancePatchTarget.Random();
        target.Words = ["dun"];
        await PersistAsync(target);

        await patchAsync(target.Id, p => p.Delete(x => x.Words));
        await patchAsync(target.Id, p => p.Insert(x => x.Words, "reborn"));

        (await loadAsync(target.Id)).Words.ShouldBe(["reborn"]);
    }

    // Marten patching_api.insert_first_complex_element; Polecat insert_complex_element
    [Fact]
    public async Task insert_complex_element()
    {
        skipUnlessPatching();
        var target = CompliancePatchTarget.Random(true);
        var initialCount = target.Children.Length;
        var child = CompliancePatchChild.Random();
        await PersistAsync(target);

        await patchAsync(target.Id, p => p.Insert(x => x.Children, child));

        var loaded = await loadAsync(target.Id);
        loaded.Children.Length.ShouldBe(initialCount + 1);
        loaded.Children.Last().Id.ShouldBe(child.Id);
    }

    // Marten and Polecat patching_api.insert_if_not_exists_last_complex_element
    [Fact]
    public async Task insert_if_not_exists_last_complex_element()
    {
        skipUnlessPatching();
        var target = CompliancePatchTarget.Random(true);
        var initialCount = target.Children.Length;
        var child = CompliancePatchChild.Random();
        var child2 = CompliancePatchChild.Random();
        await PersistAsync(target);

        await patchAsync(target.Id, p => p.Insert(x => x.Children, child));
        var loaded = await loadAsync(target.Id);
        loaded.Children.Length.ShouldBe(initialCount + 1);
        loaded.Children.Last().Id.ShouldBe(child.Id);

        await patchAsync(target.Id, p => p.InsertIfNotExists(x => x.Children, child));
        loaded = await loadAsync(target.Id);
        loaded.Children.Length.ShouldBe(initialCount + 1);
        loaded.Children.Last().Id.ShouldBe(child.Id);

        await patchAsync(target.Id, p => p.InsertIfNotExists(x => x.Children, child2));
        loaded = await loadAsync(target.Id);
        loaded.Children.Length.ShouldBe(initialCount + 2);
        loaded.Children.Last().Id.ShouldBe(child2.Id);
    }

    // Marten patching_api.insert_if_not_exists_last_complex_element_by_predicate
    [Fact]
    public async Task insert_if_not_exists_last_complex_element_by_predicate()
    {
        skipUnlessElementPredicates();
        var target = CompliancePatchTarget.Random(true);
        var initialCount = target.Children.Length;
        var child = CompliancePatchChild.Random();
        var child2 = CompliancePatchChild.Random();
        await PersistAsync(target);

        await patchAsync(target.Id, p => p.Insert(x => x.Children, child));
        var loaded = await loadAsync(target.Id);
        loaded.Children.Length.ShouldBe(initialCount + 1);
        loaded.Children.Last().Id.ShouldBe(child.Id);

        await patchAsync(target.Id, p => p.InsertIfNotExists(x => x.Children, child, x => x.Id == child.Id));
        loaded = await loadAsync(target.Id);
        loaded.Children.Length.ShouldBe(initialCount + 1);
        loaded.Children.Last().Id.ShouldBe(child.Id);

        await patchAsync(target.Id, p => p.InsertIfNotExists(x => x.Children, child2, x => x.Id == child2.Id));
        loaded = await loadAsync(target.Id);
        loaded.Children.Length.ShouldBe(initialCount + 2);
        loaded.Children.Last().Id.ShouldBe(child2.Id);
    }

    // ------------------------------------------------------------ Rename

    // Marten and Polecat patching_api.rename_shallow_prop
    [Fact]
    public async Task rename_shallow_prop()
    {
        skipUnlessPatching();
        var target = CompliancePatchTarget.Random(true);
        target.String = "Foo";
        target.AnotherString = "Bar";
        await PersistAsync(target);

        await patchAsync(target.Id, p => p.Rename(stored(nameof(CompliancePatchTarget.String)), x => x.AnotherString!));

        var loaded = await loadAsync(target.Id);
        loaded.AnotherString.ShouldBe("Foo");
        loaded.String.ShouldBeNull();
    }

    // Marten and Polecat patching_api.rename_deep_prop
    [Fact]
    public async Task rename_deep_prop()
    {
        skipUnlessPatching();
        var target = CompliancePatchTarget.Random(true);
        target.Inner!.String = "Foo";
        target.Inner.AnotherString = "Bar";
        await PersistAsync(target);

        await patchAsync(target.Id,
            p => p.Rename(stored(nameof(CompliancePatchInner.String)), x => x.Inner!.AnotherString!));

        var loaded = await loadAsync(target.Id);
        loaded.Inner!.AnotherString.ShouldBe("Foo");
        loaded.Inner.String.ShouldBeNull();
    }

    // ------------------------------------------------------------ Remove

    // Marten and Polecat patching_api.remove_primitive_element
    [Fact]
    public async Task remove_primitive_element()
    {
        skipUnlessPatching();
        var target = CompliancePatchTarget.Random();
        target.NumberArray = [1, 2, 3];
        await PersistAsync(target);

        await patchAsync(target.Id, p => p.Remove(x => x.NumberArray, 2));

        var loaded = await loadAsync(target.Id);
        loaded.NumberArray.Length.ShouldBe(2);
        loaded.NumberArray.ShouldBe(exceptFirst(target.NumberArray, 2).ToArray());
    }

    /// <remarks>
    /// Marten's <c>remove_primitive_element</c> picks from distinct values, so it cannot tell
    /// <see cref="RemoveAction.RemoveFirst" /> (the default) from <see cref="RemoveAction.RemoveAll" />; Fisher's fact
    /// repeats the value.
    /// </remarks>
    // Fisher patching_documents.remove_takes_the_first_match_by_default
    [Fact]
    public async Task remove_takes_the_first_match_by_default()
    {
        skipUnlessPatching();
        var target = CompliancePatchTarget.Random();
        target.NumberArray = [1, 2, 3, 2];
        await PersistAsync(target);

        await patchAsync(target.Id, p => p.Remove(x => x.NumberArray, 2));

        (await loadAsync(target.Id)).NumberArray.ShouldBe([1, 3, 2]);
    }

    // Marten and Polecat patching_api.remove_repeated_primitive_elements; Fisher remove_all_takes_every_match
    [Fact]
    public async Task remove_repeated_primitive_elements()
    {
        skipUnlessPatching();
        var target = CompliancePatchTarget.Random();
        target.NumberArray = [1, 2, 1, 3, 1];
        await PersistAsync(target);

        await patchAsync(target.Id, p => p.Remove(x => x.NumberArray, 1, RemoveAction.RemoveAll));

        (await loadAsync(target.Id)).NumberArray.ShouldBe([2, 3]);
    }

    // Marten and Polecat patching_api.remove_complex_element
    [Fact]
    public async Task remove_complex_element()
    {
        skipUnlessPatching();
        var target = CompliancePatchTarget.Random(true);
        var initialCount = target.Children.Length;
        var child = target.Children[1];
        await PersistAsync(target);

        await patchAsync(target.Id, p => p.Remove(x => x.Children, child));

        var loaded = await loadAsync(target.Id);
        loaded.Children.Length.ShouldBe(initialCount - 1);
        loaded.Children.ShouldNotContain(t => t.Id == child.Id);
    }

    // Marten and Polecat patching_api.remove_complex_element_key; Fisher dictionary_append_and_remove
    [Fact]
    public async Task remove_complex_element_key()
    {
        skipUnlessPatching();
        var target = CompliancePatchTarget.Random(true);
        target.ChildrenDictionary.Add("whatever", CompliancePatchChild.Random());
        var initialCount = target.ChildrenDictionary.Count;
        await PersistAsync(target);

        await patchAsync(target.Id, p => p.Remove(x => x.ChildrenDictionary, "whatever"));

        var loaded = await loadAsync(target.Id);
        loaded.ChildrenDictionary.Count.ShouldBe(initialCount - 1);
        loaded.ChildrenDictionary.ShouldNotContainKey("whatever");
    }

    // Marten patching_api.remove_complex_element_by_predicate; Fisher remove_by_predicate
    [Fact]
    public async Task remove_complex_element_by_predicate()
    {
        skipUnlessElementPredicates();
        var target = CompliancePatchTarget.Random();
        target.Children = [CompliancePatchChild.Random(), CompliancePatchChild.Random(), CompliancePatchChild.Random(), CompliancePatchChild.Random()];
        var child = target.Children[2];
        await PersistAsync(target);

        await patchAsync(target.Id, p => p.Remove(x => x.Children, x => x.Id == child.Id));

        var loaded = await loadAsync(target.Id);
        loaded.Children.Length.ShouldBe(3);
        loaded.Children.ShouldNotContain(t => t.Id == child.Id);
    }

    /// <remarks>
    /// The predicate matches every element but one. Under <see cref="RemoveAction.RemoveAll" /> every match goes.
    /// Marten's original fact used the default action and expected the same, which marten#6406 changed: the predicate
    /// form now honours the action as the value form does (see
    /// <see cref="remove_by_predicate_honours_remove_first" />).
    /// </remarks>
    // Marten patching_api.remove_complex_elements_by_predicate
    [Fact]
    public async Task remove_complex_elements_by_predicate()
    {
        skipUnlessElementPredicates();
        var target = CompliancePatchTarget.Random();
        target.Children = [CompliancePatchChild.Random(), CompliancePatchChild.Random(), CompliancePatchChild.Random(), CompliancePatchChild.Random()];
        var child = target.Children[1];
        await PersistAsync(target);

        await patchAsync(target.Id, p => p.Remove(x => x.Children, x => x.Id != child.Id, RemoveAction.RemoveAll));

        var loaded = await loadAsync(target.Id);
        loaded.Children.Length.ShouldBe(1);
        loaded.Children.ShouldContain(t => t.Id == child.Id);
    }

    /// <summary>
    /// marten#6406: the predicate form of <c>Remove</c> honours <see cref="RemoveAction" /> exactly as the value form
    /// does, with the same default. <see cref="RemoveAction.RemoveFirst" />, said or defaulted, takes only the first
    /// element the predicate matches.
    /// </summary>
    // Marten patching_api (marten#6406); the predicate counterpart of remove_takes_the_first_match_by_default
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task remove_by_predicate_honours_remove_first(bool saysRemoveFirst)
    {
        skipUnlessElementPredicates();
        Assert.SkipUnless(theFixture.PatchRemoveByPredicateHonoursRemoveAction,
            "This store removes every predicate match whatever the RemoveAction (marten#6406).");

        var target = CompliancePatchTarget.Random();
        target.Children = [CompliancePatchChild.Random(), CompliancePatchChild.Random(), CompliancePatchChild.Random(), CompliancePatchChild.Random()];
        var kept = target.Children[1];
        await PersistAsync(target);

        await patchAsync(target.Id, saysRemoveFirst
            ? p => p.Remove(x => x.Children, x => x.Id != kept.Id, RemoveAction.RemoveFirst)
            : p => p.Remove(x => x.Children, x => x.Id != kept.Id));

        // Children 0, 2 and 3 match; only the first of them goes
        (await loadAsync(target.Id)).Children.Select(x => x.Id)
            .ShouldBe(target.Children.Skip(1).Select(x => x.Id).ToArray());
    }

    // Marten patching_api.remove_complex_nested_elements_by_predicate
    [Fact]
    public async Task remove_complex_nested_elements_by_predicate()
    {
        skipUnlessElementPredicates();
        var target = CompliancePatchTarget.Random(true);
        var initialLength = target.NestedObject!.Children.Length;
        var item = target.NestedObject.Children[1];
        await PersistAsync(target);

        await patchAsync(target.Id, p => p.Remove(x => x.NestedObject!.Children, x => x.Id == item.Id));

        var loaded = await loadAsync(target.Id);
        loaded.NestedObject!.Children.Length.ShouldBe(initialLength - 1);
        loaded.NestedObject.Children.ShouldNotContain(x => x.Id == item.Id);
    }

    private void skipUnlessRemoveLeavesAnAbsentMemberAbsent()
    {
        skipUnlessPatching();
        Assert.SkipUnless(theFixture.PatchRemoveLeavesAnAbsentMemberAbsent,
            "This store does not leave an absent member absent on a patch Remove (jasperfx#1498).");
    }

    /// <summary>
    /// A target whose <see cref="CompliancePatchTarget.OptionalNumbers" /> and
    /// <see cref="CompliancePatchTarget.OptionalChildren" /> were stored and then patched away, so the stored JSON has
    /// neither member.
    /// </summary>
    private async Task<CompliancePatchTarget> persistWithoutOptionalArraysAsync(CompliancePatchChild child)
    {
        var target = CompliancePatchTarget.Random();
        target.Number = 42;
        target.OptionalNumbers = [3];
        target.OptionalChildren = [child];
        await PersistAsync(target);

        await patchAsync(target.Id, p => p.Delete(x => x.OptionalNumbers));
        await patchAsync(target.Id, p => p.Delete(x => x.OptionalChildren));

        var loaded = await loadAsync(target.Id);
        loaded.OptionalNumbers.ShouldBeNull();
        loaded.OptionalChildren.ShouldBeNull();

        return target;
    }

    /// <summary>
    /// What a remove from an absent member must leave behind: the document as it was, the member still absent rather
    /// than an empty array (Polecat before polecat#1267) or a failed update over a NULL document (Marten before
    /// marten#6407).
    /// </summary>
    private async Task shouldBeUnchangedAsync(CompliancePatchTarget target)
    {
        var loaded = await loadAsync(target.Id);
        loaded.Number.ShouldBe(42);
        loaded.String.ShouldBe(target.String);
        loaded.NumberArray.ShouldBe(target.NumberArray);
        loaded.OptionalNumbers.ShouldBeNull();
        loaded.OptionalChildren.ShouldBeNull();
    }

    // Marten patching_api.remove_all_from_an_absent_member_leaves_document_unchanged (marten#6407);
    // Polecat remove_from_an_absent_member_leaves_the_document_unchanged (polecat#1267)
    [Theory]
    [InlineData(RemoveAction.RemoveFirst)]
    [InlineData(RemoveAction.RemoveAll)]
    public async Task remove_a_value_from_an_absent_member_leaves_the_document_unchanged(RemoveAction action)
    {
        skipUnlessRemoveLeavesAnAbsentMemberAbsent();
        var target = await persistWithoutOptionalArraysAsync(CompliancePatchChild.Random());

        await patchAsync(target.Id, p => p.Remove(x => x.OptionalNumbers!, 3, action));

        await shouldBeUnchangedAsync(target);
    }

    // Polecat remove_of_an_object_from_an_absent_member_leaves_the_document_unchanged (polecat#1267)
    [Theory]
    [InlineData(RemoveAction.RemoveFirst)]
    [InlineData(RemoveAction.RemoveAll)]
    public async Task remove_an_object_from_an_absent_member_leaves_the_document_unchanged(RemoveAction action)
    {
        skipUnlessRemoveLeavesAnAbsentMemberAbsent();
        var child = CompliancePatchChild.Random();
        var target = await persistWithoutOptionalArraysAsync(child);

        await patchAsync(target.Id, p => p.Remove(x => x.OptionalChildren!, child, action));

        await shouldBeUnchangedAsync(target);
    }

    // Marten patching_api.remove_by_predicate_from_an_absent_member_leaves_document_unchanged (marten#6407)
    [Theory]
    [InlineData(RemoveAction.RemoveFirst)]
    [InlineData(RemoveAction.RemoveAll)]
    public async Task remove_by_predicate_from_an_absent_member_leaves_the_document_unchanged(RemoveAction action)
    {
        skipUnlessRemoveLeavesAnAbsentMemberAbsent();
        skipUnlessElementPredicates();
        var child = CompliancePatchChild.Random();
        var target = await persistWithoutOptionalArraysAsync(child);

        await patchAsync(target.Id, p => p.Remove(x => x.OptionalChildren!, x => x.Id == child.Id, action));

        await shouldBeUnchangedAsync(target);
    }

    // ------------------------------------------------------------ Delete

    // Marten and Polecat patching_api.delete_redundant_property
    [Fact]
    public async Task delete_redundant_property()
    {
        skipUnlessPatching();
        var target = CompliancePatchTarget.Random();
        await PersistAsync(target);

        await patchAsync(target.Id, p => p.Delete(stored(nameof(CompliancePatchTarget.String))));

        (await loadAsync(target.Id)).String.ShouldBeNull();
    }

    // Marten and Polecat patching_api.delete_redundant_nested_property; Fisher set_and_delete_relative_to_a_parent
    [Fact]
    public async Task delete_redundant_nested_property()
    {
        skipUnlessPatching();
        var target = CompliancePatchTarget.Random(true);
        await PersistAsync(target);

        await patchAsync(target.Id, p => p.Delete(stored(nameof(CompliancePatchInner.String)), t => t.Inner));

        (await loadAsync(target.Id)).Inner!.String.ShouldBeNull();
    }

    // Marten and Polecat patching_api.delete_existing_property
    [Fact]
    public async Task delete_existing_property()
    {
        skipUnlessPatching();
        var target = CompliancePatchTarget.Random(true);
        await PersistAsync(target);

        await patchAsync(target.Id, p => p.Delete(t => t.Inner));

        (await loadAsync(target.Id)).Inner.ShouldBeNull();
    }

    // Marten patching_api.delete_property_from_many_documents (its raw SQL filter becomes a LINQ one)
    [Fact]
    public async Task delete_property_from_many_documents()
    {
        skipUnlessPatching();
        var targets = Enumerable.Range(0, 15).Select(_ => CompliancePatchTarget.Random()).ToArray();
        await PersistAsync(targets);

        await using (var session = LightweightSession())
        {
            theFixture.PatchWhere<CompliancePatchTarget>(session, x => x.Color == "Blue")
                .Delete(stored(nameof(CompliancePatchTarget.String)));
            await session.SaveChangesAsync(Cancellation);
        }

        await using var query = QuerySession();
        var all = await query.Query<CompliancePatchTarget>().ToListAsync(Cancellation);
        all.Count.ShouldBe(15);
        all.Count(t => t.String != null).ShouldBe(0);
    }

    // ------------------------------------------------------------ Composition and the unit of work

    // Marten and Polecat patching_api.able_to_chain_patch_operations; Fisher chained_steps_compose_in_one_statement
    [Fact]
    public async Task able_to_chain_patch_operations()
    {
        skipUnlessPatching();
        var target = CompliancePatchTarget.Random(true);
        target.Number = 5;
        await PersistAsync(target);

        await patchAsync(target.Id, p => p.Set(x => x.Number, 10).Increment(x => x.Number, 10));

        (await loadAsync(target.Id)).Number.ShouldBe(20);
    }

    // Fisher patching_documents.patch_by_predicate_touches_every_match
    [Fact]
    public async Task patch_by_predicate_touches_every_match()
    {
        skipUnlessPatching();
        var first = CompliancePatchTarget.Random();
        first.Number = 3;
        var second = CompliancePatchTarget.Random();
        second.Number = 9;
        var untouched = CompliancePatchTarget.Random();
        untouched.Number = 0;
        await PersistAsync(first, second, untouched);

        await using (var session = LightweightSession())
        {
            theFixture.PatchWhere<CompliancePatchTarget>(session, x => x.Number > 0).Increment(x => x.Number, 10);
            await session.SaveChangesAsync(Cancellation);
        }

        (await loadAsync(first.Id)).Number.ShouldBe(13);
        (await loadAsync(second.Id)).Number.ShouldBe(19);
        (await loadAsync(untouched.Id)).Number.ShouldBe(0);
    }

    // Fisher patching_documents.a_patch_commits_with_the_rest_of_the_unit_of_work
    [Fact]
    public async Task a_patch_commits_with_the_rest_of_the_unit_of_work()
    {
        skipUnlessPatching();
        var target = CompliancePatchTarget.Random();
        target.Number = 3;
        await PersistAsync(target);

        await using (var session = LightweightSession())
        {
            patch(session, target.Id).Increment(x => x.Number, 1);
            session.Store(CompliancePatchTarget.Random());
            await session.SaveChangesAsync(Cancellation);
        }

        (await loadAsync(target.Id)).Number.ShouldBe(4);

        await using var query = QuerySession();
        (await query.Query<CompliancePatchTarget>().CountAsync(Cancellation)).ShouldBe(2);
    }

    // Polecat patching_api.patch_and_load_should_return_updated_result: a patch is not visible until it commits
    [Fact]
    public async Task a_patch_is_not_visible_until_it_commits()
    {
        skipUnlessPatching();
        var target = CompliancePatchTarget.Random();
        target.Number = 1;
        await PersistAsync(target);

        await using var session = LightweightSession();
        patch(session, target.Id).Set(x => x.Number, 2);

        (await loadAsync(target.Id)).Number.ShouldBe(1);

        await session.SaveChangesAsync(Cancellation);

        (await loadAsync(target.Id)).Number.ShouldBe(2);
    }

    /// <remarks>
    /// The version is not in the JSON, so nothing in the JSON mutation moves it: the store has to. Without that an
    /// optimistic-concurrency type stops seeing patched writes. Observed through the <c>IVersioned</c> member.
    /// </remarks>
    // Fisher patching_documents.a_patch_moves_the_version_and_the_timestamp (the version half)
    [Fact]
    public async Task a_patch_moves_the_version()
    {
        skipUnlessPatching();
        Assert.SkipUnless(theFixture.SupportsOptimisticConcurrency,
            "This store does not implement Guid optimistic concurrency (jasperfx#819).");

        var shipment = new ComplianceShipment { Id = Guid.NewGuid(), Supplier = "Acme", Status = "one" };
        await PersistAsync(shipment);

        await using var query = QuerySession();
        var before = (await query.LoadAsync<ComplianceShipment>(shipment.Id, Cancellation)).ShouldNotBeNull().Version;

        await using (var session = LightweightSession())
        {
            theFixture.Patch<ComplianceShipment>(session, shipment.Id).Set(x => x.Status, "two");
            await session.SaveChangesAsync(Cancellation);
        }

        await using var after = QuerySession();
        var loaded = (await after.LoadAsync<ComplianceShipment>(shipment.Id, Cancellation)).ShouldNotBeNull();
        loaded.Status.ShouldBe("two");
        loaded.Version.ShouldNotBe(before);
    }

    /// <remarks>A soft-deleted row is not there to every other read, so a patch must not reach one either.</remarks>
    // Fisher patching_documents.a_patch_does_not_reach_a_soft_deleted_document
    [Fact]
    public async Task a_patch_does_not_reach_a_soft_deleted_document()
    {
        skipUnlessPatching();
        Assert.SkipUnless(theFixture.SupportsSoftDeleteOperators,
            "This store does not implement the soft-delete seam (jasperfx#785).");

        var id = Guid.NewGuid();
        await PersistAsync(new ComplianceArchivable { Id = id, Title = "here" });

        await using (var session = LightweightSession())
        {
            session.Delete<ComplianceArchivable>(id);
            await session.SaveChangesAsync(Cancellation);
        }

        await using (var session = LightweightSession())
        {
            theFixture.Patch<ComplianceArchivable>(session, id).Set(x => x.Title, "changed");
            await session.SaveChangesAsync(Cancellation);
        }

        await using var query = QuerySession();
        var rows = await theFixture.QuerySoftDeletedAsync<ComplianceArchivable>(query,
            SoftDeleteFilter.MaybeDeleted, Cancellation);
        rows.Single(x => x.Id == id).Title.ShouldBe("here");
    }

    // ------------------------------------------------------------ An empty patch (marten#6361, polecat#1242)

    private async Task<ComplianceWidget> storeWidgetAsync()
    {
        var widget = new ComplianceWidget { Id = Guid.NewGuid(), Name = "original", Weight = 1 };
        await PersistAsync(widget);
        return widget;
    }

    private async Task<ComplianceWidget> loadWidgetAsync(Guid id)
    {
        await using var query = QuerySession();
        return (await query.LoadAsync<ComplianceWidget>(id, Cancellation)).ShouldNotBeNull();
    }

    // Marten Bug_6361_an_empty_patch_is_a_no_op.an_empty_patch_by_id_alone; Polecat
    // Bug_1242_an_empty_patch_is_a_no_op.an_empty_patch_by_id_alone_saves_nothing; Fisher an_empty_patch_does_nothing
    [Fact]
    public async Task an_empty_patch_by_id_alone_saves_nothing()
    {
        skipUnlessPatching();
        var widget = await storeWidgetAsync();

        await using (var session = LightweightSession())
        {
            theFixture.Patch<ComplianceWidget>(session, widget.Id);
            await session.SaveChangesAsync(Cancellation);
        }

        var loaded = await loadWidgetAsync(widget.Id);
        loaded.Name.ShouldBe("original");
        loaded.Weight.ShouldBe(1);
    }

    // Marten Bug_6361.an_empty_patch_by_filter_alone; Polecat Bug_1242.an_empty_patch_by_filter_alone_saves_nothing
    [Fact]
    public async Task an_empty_patch_by_filter_alone_saves_nothing()
    {
        skipUnlessPatching();
        var widget = await storeWidgetAsync();

        await using (var session = LightweightSession())
        {
            theFixture.PatchWhere<ComplianceWidget>(session, x => x.Name == "original");
            await session.SaveChangesAsync(Cancellation);
        }

        (await loadWidgetAsync(widget.Id)).Name.ShouldBe("original");
    }

    // Marten Bug_6361.an_empty_patch_beside_other_work; Polecat
    // Bug_1242.an_empty_patch_beside_other_work_leaves_that_work_to_save
    [Fact]
    public async Task an_empty_patch_beside_other_work_leaves_that_work_to_save()
    {
        skipUnlessPatching();
        var widget = await storeWidgetAsync();
        var other = new ComplianceWidget { Id = Guid.NewGuid(), Name = "other" };

        await using (var session = LightweightSession())
        {
            theFixture.Patch<ComplianceWidget>(session, widget.Id);
            session.Store(other);
            theFixture.Patch<ComplianceWidget>(session, widget.Id).Set(x => x.Weight, 5);
            theFixture.Patch<ComplianceWidget>(session, Guid.NewGuid());
            await session.SaveChangesAsync(Cancellation);
        }

        (await loadWidgetAsync(widget.Id)).Weight.ShouldBe(5);
        (await loadWidgetAsync(other.Id)).Name.ShouldBe("other");
    }

    /// <remarks>
    /// Marten's version also shrinks the batch page to three operations (<c>UpdateBatchSize</c>), which is store
    /// configuration; this keeps the interleaving, which is the part every store has to get right.
    /// </remarks>
    // Marten Bug_6361.empty_patches_spanning_more_than_one_page
    [Fact]
    public async Task many_empty_patches_interleaved_with_other_work()
    {
        skipUnlessPatching();
        var widget = await storeWidgetAsync();

        var others = new ComplianceWidget[4];
        await using (var session = LightweightSession())
        {
            for (var i = 0; i < others.Length; i++)
            {
                theFixture.Patch<ComplianceWidget>(session, widget.Id);
                others[i] = new ComplianceWidget { Id = Guid.NewGuid(), Name = "other" + i };
                session.Store(others[i]);
            }

            theFixture.Patch<ComplianceWidget>(session, widget.Id).Increment(x => x.Weight);
            theFixture.Patch<ComplianceWidget>(session, widget.Id);
            await session.SaveChangesAsync(Cancellation);
        }

        (await loadWidgetAsync(widget.Id)).Weight.ShouldBe(2);
        foreach (var other in others)
        {
            (await loadWidgetAsync(other.Id)).Name.ShouldBe(other.Name);
        }
    }
}
