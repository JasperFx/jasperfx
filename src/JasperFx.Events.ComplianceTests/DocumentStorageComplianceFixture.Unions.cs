using System;
using System.Threading.Tasks;

namespace JasperFx.Events.ComplianceTests;

// jasperfx#1529: the seams of the union facts in LinqWhereCompliance and PatchingCompliance. The flags and the hook are
// declared on every target framework, so a fixture can set them from one source file; the facts and the union types
// they use compile only on .NET 11, where C# unions exist (see the README's "C# union types" section).
public abstract partial class DocumentStorageComplianceFixture
{
    /// <summary>
    /// Does this store store and query a document member typed as a C# union (jasperfx#1529)? Gates the union facts of
    /// <see cref="LinqWhereCompliance{TFixture}" /> and, with <see cref="SupportsPatching" />, of
    /// <see cref="PatchingCompliance{TFixture}" />.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Default <b>false</b>. The facts exist only on .NET 11 (<c>NET11_0_OR_GREATER</c>), so on an earlier target this
    /// flag changes nothing. A union is stored as its bare active case, as System.Text.Json writes it; a store
    /// serializing with something else (Marten's Newtonsoft option) refuses union members and leaves this off for that
    /// configuration.
    /// </para>
    /// <para>
    /// The unions the facts use are hand-written (<c>[Union]</c> structs implementing <c>IUnion</c>) rather than
    /// declared with the C# 15 <c>union</c> keyword, so the sources compile at the package's C# 13 floor. JasperFx,
    /// System.Text.Json and the stores' LINQ treat the two the same.
    /// </para>
    /// </remarks>
    public virtual bool SupportsUnionTypes => false;

    /// <summary>
    /// Does this store implement <see cref="OverwriteStoredJsonAsync{T}" />? Gates the union fact about rows written
    /// before a case gained a property (marten#6329, polecat#1235). Default <b>false</b>.
    /// </summary>
    public virtual bool SupportsOverwritingStoredJson => false;

    /// <summary>
    /// Replace the stored JSON body of the existing document <typeparamref name="T" /> with id <paramref name="id" />
    /// by <paramref name="json" />, as an earlier version of the application would have written it, without going
    /// through the current serializer: an <c>UPDATE</c> of the data column in Marten, Polecat and Fisher. Member names in
    /// <paramref name="json" /> already follow <see cref="StoredMemberName" />. Only called when
    /// <see cref="SupportsOverwritingStoredJson" /> is true.
    /// </summary>
    public virtual Task OverwriteStoredJsonAsync<T>(object id, string json) where T : notnull
        => throw new NotSupportedException(
            $"{GetType().FullName} does not implement OverwriteStoredJsonAsync; leave SupportsOverwritingStoredJson false.");
}
