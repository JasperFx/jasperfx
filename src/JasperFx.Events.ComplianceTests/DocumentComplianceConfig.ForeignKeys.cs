using System;
using System.Collections.Generic;

namespace JasperFx.Events.ComplianceTests;

public sealed partial class DocumentComplianceConfig
{
    /// <summary>
    /// Foreign keys from one document type to another, as every store declares them with
    /// <c>Schema.For&lt;TDocument&gt;().ForeignKey&lt;TReferenced&gt;(x =&gt; x.Member)</c> (jasperfx#1488).
    /// </summary>
    /// <remarks>
    /// <para>
    /// A precondition the config has to carry, by the jasperfx#672 rule: the constraint is declared on
    /// each store's own options object, so a suite that could not ask for it would leave each fixture to
    /// guess. <see cref="DocumentForeignKeyCompliance{TFixture}" /> is the only suite that populates it.
    /// </para>
    /// <para>
    /// Ignoring this does not make the suite skip: gate it with
    /// <see cref="DocumentStorageComplianceFixture.SupportsDocumentForeignKeys" />. A fixture that flips
    /// the gate and drops the replay fails the facts that expect a write to be refused.
    /// </para>
    /// </remarks>
    public List<DocumentForeignKeyDeclaration> ForeignKeys { get; } = new();

    /// <inheritdoc cref="ForeignKeys" />
    /// <param name="memberName">The member on <typeparamref name="TDocument" /> holding the referenced id.</param>
    /// <param name="cascadeDeletes">
    /// True to delete the referencing documents with the referenced one (<c>ON DELETE CASCADE</c>); false
    /// to refuse the delete while a reference exists, which is the default on every store.
    /// </param>
    public DocumentComplianceConfig AddForeignKey<TDocument, TReferenced>(string memberName,
        bool cascadeDeletes = false)
        where TDocument : notnull
        where TReferenced : notnull
    {
        ForeignKeys.Add(new DocumentForeignKeyDeclaration(typeof(TDocument), memberName, typeof(TReferenced),
            cascadeDeletes));
        return this;
    }

    /// <summary>
    /// Foreign keys from a document member to a table the store does not own (jasperfx#1488). Marten and
    /// Polecat spell it <c>ForeignKey(x =&gt; x.Member, schemaName, tableName, columnName)</c>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The fixture owns the external table: it creates it in the store's schema, before the store builds
    /// its own tables, with a single integer key column named <see cref="ExternalForeignKeyDeclaration.ColumnName" />,
    /// and seeds rows through <see cref="DocumentStorageComplianceFixture.InsertExternalRowsAsync" />.
    /// </para>
    /// <para>
    /// Gated by <see cref="DocumentStorageComplianceFixture.SupportsExternalTableForeignKeys" />.
    /// </para>
    /// </remarks>
    public List<ExternalForeignKeyDeclaration> ExternalForeignKeys { get; } = new();

    /// <inheritdoc cref="ExternalForeignKeys" />
    public DocumentComplianceConfig AddExternalForeignKey<TDocument>(string memberName, string tableName,
        string columnName = "id")
        where TDocument : notnull
    {
        ExternalForeignKeys.Add(new ExternalForeignKeyDeclaration(typeof(TDocument), memberName, tableName,
            columnName));
        return this;
    }
}

/// <summary>
/// One foreign key between two document types. See <see cref="DocumentComplianceConfig.ForeignKeys" />.
/// </summary>
/// <param name="DocumentType">The referencing document.</param>
/// <param name="MemberName">The member holding the referenced document's id.</param>
/// <param name="ReferencedType">The referenced document.</param>
/// <param name="CascadeDeletes">Whether deleting the referenced document deletes the referencing ones.</param>
public sealed record DocumentForeignKeyDeclaration(
    Type DocumentType,
    string MemberName,
    Type ReferencedType,
    bool CascadeDeletes);

/// <summary>
/// One foreign key from a document member to a table outside the store. See
/// <see cref="DocumentComplianceConfig.ExternalForeignKeys" />.
/// </summary>
/// <param name="DocumentType">The referencing document.</param>
/// <param name="MemberName">The member holding the external key. An <see cref="int" /> on every suite document.</param>
/// <param name="TableName">The external table, in the store's own schema.</param>
/// <param name="ColumnName">The external table's integer key column.</param>
public sealed record ExternalForeignKeyDeclaration(
    Type DocumentType,
    string MemberName,
    string TableName,
    string ColumnName);
