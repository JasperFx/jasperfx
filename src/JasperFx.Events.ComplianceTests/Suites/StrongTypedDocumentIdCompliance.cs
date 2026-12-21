using System;
using System.Linq;
using System.Threading.Tasks;
using JasperFx.Events.Documents;
using Shouldly;
using Xunit;

namespace JasperFx.Events.ComplianceTests;

/// <summary>
/// Documents keyed by strong-typed identifiers wrapping <see cref="int" />, <see cref="long" /> and
/// <see cref="string" />: assignment, load, insert and update, delete, existence, the identity in a LINQ
/// <c>Where</c> / <c>OrderBy</c> / <c>Select</c>, and the refusal of an identity of the wrong type (jasperfx#1471).
/// </summary>
/// <remarks>
/// <para>
/// Ported from Marten's <c>ValueTypeTests.StrongTypedId.int_based_document_operations</c>,
/// <c>long_based_document_operations</c>, <c>string_id_document_operations</c> and
/// <c>check_exists_with_strong_typed_ids</c>, whose near-verbatim copies are Polecat's
/// <c>Polecat.DocumentDbTests.StrongTypedId.int_based_document_operations</c>, <c>long_based_document_operations</c>
/// and <c>string_based_document_operations</c>. The <see cref="Guid" /> backing is already in
/// <see cref="DocumentLoadAndStoreCompliance{TFixture}" />.
/// </para>
/// <para>
/// <b>Left in the stores:</b> the identity-map and dirty-checking facts (no shared session tracking), bulk insert
/// (not on the contract), delete by a strong-typed id (the contract deletes by <see cref="Guid" />, <see cref="string" />
/// or the document), Marten's <c>IsOneOf</c> (a store operator; <c>Contains</c> over a captured array is the shared
/// spelling), and the generator-specific variants (Vogen, StronglyTypedId, nullable <c>Id</c>), which re-run the
/// same facts over another wrapper type.
/// </para>
/// </remarks>
[RequiresCapability("SupportsStrongTypedNumericAndStringIds")]
public abstract class StrongTypedDocumentIdCompliance<TFixture> : DocumentStorageComplianceSuite<TFixture>
    where TFixture : DocumentStorageComplianceFixture, new()
{
    private static readonly Action<DocumentComplianceConfig> _configuration = config =>
    {
        config.SchemaName = "compliance_strong_typed_ids";
        config.AddDocumentType<ComplianceBill>();
        config.AddDocumentType<ComplianceParcel>();
        config.AddDocumentType<ComplianceVoucher>();
        config.RegisterValueType<BillNumber>();
        config.RegisterValueType<ParcelNumber>();
        config.RegisterValueType<VoucherCode>();
    };

    protected override Action<DocumentComplianceConfig> Configuration => _configuration;

    public override async ValueTask InitializeAsync()
    {
        await theFixture.InitializeAsync().ConfigureAwait(false);

        if (!theFixture.SupportsStrongTypedNumericAndStringIds)
        {
            return;
        }

        await theFixture.ConfigureAsync(Configuration).ConfigureAwait(false);
        await theFixture.CleanDocumentDataAsync().ConfigureAwait(false);
    }

    private void skipUnlessSupported()
        => Assert.SkipUnless(theFixture.SupportsStrongTypedNumericAndStringIds,
            "This store does not support int, long and string strong-typed identifiers (jasperfx#1471).");

    private Type mismatchException()
    {
        var type = theFixture.DocumentIdTypeMismatchExceptionType;
        Assert.SkipWhen(type == null, "This store names no exception type for an identity of the wrong type.");
        return type!;
    }

    private static ComplianceVoucher voucher(string description)
        => new() { Id = new VoucherCode("voucher-" + Guid.NewGuid().ToString("N")), Description = description };

    private async Task<T?> loadAsync<T>(object id) where T : notnull
    {
        await using var query = QuerySession();
        return await query.LoadAsync<T>(id, Cancellation);
    }

    // ------------------------------------------------------------ assignment

    // Marten int_based_document_operations.store_document_will_assign_the_identity; Polecat
    // store_document_will_assign_the_identity and store_assigns_hilo_ids
    [Fact]
    public async Task an_int_backed_identity_left_at_default_is_assigned()
    {
        skipUnlessSupported();
        var bills = Enumerable.Range(0, 5).Select(i => new ComplianceBill { Customer = "C" + i }).ToArray();

        await PersistAsync(bills);

        foreach (var bill in bills) bill.Id.Value.ShouldBeGreaterThan(0);
        bills.Select(x => x.Id).Distinct().Count().ShouldBe(5);
    }

    // Marten long_based_document_operations.store_document_will_assign_the_identity; Polecat the same
    [Fact]
    public async Task a_long_backed_identity_left_at_default_is_assigned()
    {
        skipUnlessSupported();
        var parcels = Enumerable.Range(0, 5).Select(i => new ComplianceParcel { Destination = "D" + i }).ToArray();

        await PersistAsync(parcels);

        foreach (var parcel in parcels) parcel.Id.Value.ShouldBeGreaterThan(0L);
        parcels.Select(x => x.Id).Distinct().Count().ShouldBe(5);
    }

    // Marten check_exists_with_int_strong_typed_id_hit stores an explicit Order2Id(42)
    [Fact]
    public async Task an_assigned_numeric_identity_is_kept()
    {
        skipUnlessSupported();
        var bill = new ComplianceBill { Id = new BillNumber(424242), Customer = "Kept" };
        var parcel = new ComplianceParcel { Id = new ParcelNumber(5_000_000_000L), Destination = "Kept" };

        await PersistAsync(bill);
        await PersistAsync(parcel);

        bill.Id.ShouldBe(new BillNumber(424242));
        (await loadAsync<ComplianceBill>(new BillNumber(424242))).ShouldNotBeNull().Customer.ShouldBe("Kept");
        (await loadAsync<ComplianceParcel>(new ParcelNumber(5_000_000_000L))).ShouldNotBeNull().Destination.ShouldBe("Kept");
    }

    // ------------------------------------------------------------ load

    // Marten and Polecat {int,long,string}_based_document_operations.load_document
    [Fact]
    public async Task load_by_each_backing()
    {
        skipUnlessSupported();
        var bill = new ComplianceBill { Customer = "Acme" };
        var parcel = new ComplianceParcel { Destination = "Leeds" };
        var code = voucher("Ten off");
        await PersistAsync(bill);
        await PersistAsync(parcel);
        await PersistAsync(code);

        var loadedBill = (await loadAsync<ComplianceBill>(bill.Id)).ShouldNotBeNull();
        loadedBill.Id.ShouldBe(bill.Id);
        loadedBill.Customer.ShouldBe("Acme");

        var loadedParcel = (await loadAsync<ComplianceParcel>(parcel.Id)).ShouldNotBeNull();
        loadedParcel.Id.ShouldBe(parcel.Id);
        loadedParcel.Destination.ShouldBe("Leeds");

        var loadedVoucher = (await loadAsync<ComplianceVoucher>(code.Id)).ShouldNotBeNull();
        loadedVoucher.Id.ShouldBe(code.Id);
        loadedVoucher.Description.ShouldBe("Ten off");
    }

    [Fact]
    public async Task load_of_a_missing_identity_returns_null()
    {
        skipUnlessSupported();

        (await loadAsync<ComplianceBill>(new BillNumber(987654))).ShouldBeNull();
        (await loadAsync<ComplianceParcel>(new ParcelNumber(987654L))).ShouldBeNull();
        (await loadAsync<ComplianceVoucher>(new VoucherCode("nothing-here"))).ShouldBeNull();
    }

    // ------------------------------------------------------------ insert, update, delete

    // Marten and Polecat {int,long,string}_based_document_operations.insert_a_document_smoke_test
    [Fact]
    public async Task insert_with_each_backing()
    {
        skipUnlessSupported();
        var bill = new ComplianceBill { Customer = "Inserted" };
        var parcel = new ComplianceParcel { Destination = "Inserted" };
        var code = voucher("Inserted");

        await using (var session = LightweightSession())
        {
            session.Insert(bill);
            session.Insert(parcel);
            session.Insert(code);
            await session.SaveChangesAsync(Cancellation);
        }

        (await loadAsync<ComplianceBill>(bill.Id)).ShouldNotBeNull().Customer.ShouldBe("Inserted");
        (await loadAsync<ComplianceParcel>(parcel.Id)).ShouldNotBeNull().Destination.ShouldBe("Inserted");
        (await loadAsync<ComplianceVoucher>(code.Id)).ShouldNotBeNull().Description.ShouldBe("Inserted");
    }

    // Polecat {int,long,string}_based_document_operations.update_a_document_smoke_test (Marten's copy asserts nothing)
    [Fact]
    public async Task update_with_each_backing()
    {
        skipUnlessSupported();
        var bill = new ComplianceBill { Customer = "Original" };
        var parcel = new ComplianceParcel { Destination = "Original" };
        var code = voucher("Original");
        await PersistAsync(bill);
        await PersistAsync(parcel);
        await PersistAsync(code);

        bill.Customer = "Updated";
        parcel.Destination = "Updated";
        code.Description = "Updated";
        await using (var session = LightweightSession())
        {
            session.Update(bill);
            session.Update(parcel);
            session.Update(code);
            await session.SaveChangesAsync(Cancellation);
        }

        (await loadAsync<ComplianceBill>(bill.Id)).ShouldNotBeNull().Customer.ShouldBe("Updated");
        (await loadAsync<ComplianceParcel>(parcel.Id)).ShouldNotBeNull().Destination.ShouldBe("Updated");
        (await loadAsync<ComplianceVoucher>(code.Id)).ShouldNotBeNull().Description.ShouldBe("Updated");
    }

    // Marten and Polecat {int,long,string}_based_document_operations.delete_by_document
    [Fact]
    public async Task delete_by_document_with_each_backing()
    {
        skipUnlessSupported();
        var bill = new ComplianceBill { Customer = "Delete" };
        var parcel = new ComplianceParcel { Destination = "Delete" };
        var code = voucher("Delete");
        await PersistAsync(bill);
        await PersistAsync(parcel);
        await PersistAsync(code);

        await using (var session = LightweightSession())
        {
            session.Delete(bill);
            session.Delete(parcel);
            session.Delete(code);
            await session.SaveChangesAsync(Cancellation);
        }

        (await loadAsync<ComplianceBill>(bill.Id)).ShouldBeNull();
        (await loadAsync<ComplianceParcel>(parcel.Id)).ShouldBeNull();
        (await loadAsync<ComplianceVoucher>(code.Id)).ShouldBeNull();
    }

    // Marten check_exists_with_strong_typed_ids (int, long and string, hit and miss); Polecat
    // string_based_document_operations.check_exists_with_wrapper_id
    [Fact]
    public async Task check_exists_with_each_backing()
    {
        skipUnlessSupported();
        var bill = new ComplianceBill { Customer = "Exists" };
        var parcel = new ComplianceParcel { Destination = "Exists" };
        var code = voucher("Exists");
        await PersistAsync(bill);
        await PersistAsync(parcel);
        await PersistAsync(code);

        await using var query = QuerySession();
        (await query.CheckExistsAsync<ComplianceBill>(bill.Id, Cancellation)).ShouldBeTrue();
        (await query.CheckExistsAsync<ComplianceParcel>(parcel.Id, Cancellation)).ShouldBeTrue();
        (await query.CheckExistsAsync<ComplianceVoucher>(code.Id, Cancellation)).ShouldBeTrue();

        (await query.CheckExistsAsync<ComplianceBill>(new BillNumber(999999), Cancellation)).ShouldBeFalse();
        (await query.CheckExistsAsync<ComplianceParcel>(new ParcelNumber(999999L), Cancellation)).ShouldBeFalse();
        (await query.CheckExistsAsync<ComplianceVoucher>(new VoucherCode("missing"), Cancellation)).ShouldBeFalse();
    }

    // ------------------------------------------------------------ LINQ

    // Marten and Polecat {int,long,string}_based_document_operations.use_in_LINQ_where_clause
    [Fact]
    public async Task the_identity_in_a_where_clause()
    {
        skipUnlessSupported();
        var bill = new ComplianceBill { Customer = "Where" };
        var parcel = new ComplianceParcel { Destination = "Where" };
        var code = voucher("Where");
        await PersistAsync(bill, new ComplianceBill { Customer = "Other" });
        await PersistAsync(parcel, new ComplianceParcel { Destination = "Other" });
        await PersistAsync(code, voucher("Other"));

        await using var query = QuerySession();
        (await query.Query<ComplianceBill>().FirstOrDefaultAsync(x => x.Id == bill.Id, Cancellation))
            .ShouldNotBeNull().Customer.ShouldBe("Where");
        (await query.Query<ComplianceParcel>().FirstOrDefaultAsync(x => x.Id == parcel.Id, Cancellation))
            .ShouldNotBeNull().Destination.ShouldBe("Where");
        (await query.Query<ComplianceVoucher>().FirstOrDefaultAsync(x => x.Id == code.Id, Cancellation))
            .ShouldNotBeNull().Description.ShouldBe("Where");
    }

    // Marten and Polecat int_based_document_operations.load_many and use_in_LINQ_is_one_of, with the store-neutral
    // Contains in place of IsOneOf
    [Fact]
    public async Task an_int_backed_identity_in_a_captured_collection()
    {
        skipUnlessSupported();
        var bills = Enumerable.Range(0, 4).Select(i => new ComplianceBill { Customer = "C" + i }).ToArray();
        await PersistAsync(bills);

        var wanted = new[] { bills[0].Id, bills[2].Id, bills[3].Id };

        await using var query = QuerySession();
        (await query.Query<ComplianceBill>().Where(x => wanted.Contains(x.Id)).ToListAsync(Cancellation))
            .Select(x => x.Customer).OrderBy(x => x).ShouldBe(["C0", "C2", "C3"]);
    }

    // Marten string_id_document_operations.load_many; Polecat string_based_document_operations.use_in_LINQ_is_one_of
    [Fact]
    public async Task a_string_backed_identity_in_a_captured_collection()
    {
        skipUnlessSupported();
        var codes = Enumerable.Range(0, 4).Select(i => voucher("V" + i)).ToArray();
        await PersistAsync(codes);

        var wanted = new[] { codes[1].Id, codes[2].Id };

        await using var query = QuerySession();
        (await query.Query<ComplianceVoucher>().Where(x => wanted.Contains(x.Id)).ToListAsync(Cancellation))
            .Select(x => x.Description).OrderBy(x => x).ShouldBe(["V1", "V2"]);
    }

    // Marten and Polecat {int,long}_based_document_operations.use_in_LINQ_order_clause (Marten's asserts nothing)
    [Fact]
    public async Task the_identity_in_an_order_by()
    {
        skipUnlessSupported();
        var bills = new[] { 30, 10, 20 }.Select(i => new ComplianceBill { Id = new BillNumber(i), Customer = "C" + i }).ToArray();
        var parcels = new[] { 300L, 100L, 200L }.Select(i => new ComplianceParcel { Id = new ParcelNumber(i), Destination = "D" + i }).ToArray();
        await PersistAsync(bills);
        await PersistAsync(parcels);

        await using var query = QuerySession();
        (await query.Query<ComplianceBill>().OrderBy(x => x.Id).Take(3).ToListAsync(Cancellation))
            .Select(x => x.Id.Value).ShouldBe([10, 20, 30]);
        (await query.Query<ComplianceParcel>().OrderByDescending(x => x.Id).ToListAsync(Cancellation))
            .Select(x => x.Id.Value).ShouldBe([300L, 200L, 100L]);
    }

    // Marten and Polecat {int,long,string}_based_document_operations.use_in_LINQ_select_clause (Marten's asserts nothing)
    [Fact]
    public async Task the_identity_in_a_select()
    {
        skipUnlessSupported();
        var bill = new ComplianceBill { Customer = "Select" };
        var code = voucher("Select");
        await PersistAsync(bill);
        await PersistAsync(code);

        await using var query = QuerySession();
        (await query.Query<ComplianceBill>().Select(x => x.Id).ToListAsync(Cancellation)).ShouldBe([bill.Id]);
        (await query.Query<ComplianceVoucher>().Select(x => x.Id).ToListAsync(Cancellation)).ShouldBe([code.Id]);
    }

    // ------------------------------------------------------------ the wrong identity type

    /// <remarks>
    /// The wrapped primitive is the mistake <c>LoadAsync(object)</c>'s own remarks name: it compiles and has to fail
    /// with the store's identity-type mismatch rather than answer null.
    /// </remarks>
    // Marten {int,long}_based_document_operations.throw_id_mismatch_when_wrong (1, 1L and "something")
    [Theory]
    [InlineData(1)]
    [InlineData(1L)]
    [InlineData("something")]
    public async Task loading_an_int_backed_document_by_the_wrong_type_is_refused(object id)
    {
        skipUnlessSupported();
        var expected = mismatchException();

        await using var query = QuerySession();
        var ex = await Should.ThrowAsync<Exception>(() => query.LoadAsync<ComplianceBill>(id, Cancellation));
        ex.ShouldBeAssignableTo(expected);
    }

    // Marten {int,long,string}_based_document_operations.can_not_use_just_guid_as_id and
    // can_not_use_another_guid_based_strong_typed_id_as_id
    [Fact]
    public async Task loading_by_a_guid_or_another_wrapper_is_refused()
    {
        skipUnlessSupported();
        var expected = mismatchException();

        await using var query = QuerySession();
        (await Should.ThrowAsync<Exception>(() => query.LoadAsync<ComplianceParcel>(Guid.NewGuid(), Cancellation)))
            .ShouldBeAssignableTo(expected);
        (await Should.ThrowAsync<Exception>(() =>
                query.LoadAsync<ComplianceVoucher>(new CouponCode(Guid.NewGuid()), Cancellation)))
            .ShouldBeAssignableTo(expected);
    }
}
