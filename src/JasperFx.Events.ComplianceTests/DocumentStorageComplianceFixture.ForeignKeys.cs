using System;
using System.Threading.Tasks;

namespace JasperFx.Events.ComplianceTests;

public abstract partial class DocumentStorageComplianceFixture
{
    /// <summary>
    /// Does this store enforce foreign keys between document types, replaying
    /// <see cref="DocumentComplianceConfig.ForeignKeys" />? Gates <see cref="DocumentForeignKeyCompliance{TFixture}" />
    /// (jasperfx#1488). Default <b>false</b>.
    /// </summary>
    public virtual bool SupportsDocumentForeignKeys => false;

    /// <summary>
    /// Can a document member reference a table the store does not own, replaying
    /// <see cref="DocumentComplianceConfig.ExternalForeignKeys" />? Gates the external-table facts of
    /// <see cref="DocumentForeignKeyCompliance{TFixture}" />. Default <b>false</b>.
    /// </summary>
    /// <remarks>
    /// A fixture that says true creates each declared external table, with one integer key column, before
    /// the store builds its own tables, and implements <see cref="InsertExternalRowsAsync" />.
    /// </remarks>
    public virtual bool SupportsExternalTableForeignKeys => false;

    /// <summary>
    /// Can the document's own identity be the foreign key, so a document exists only alongside the
    /// document of the same id it references? Gates one fact of <see cref="DocumentForeignKeyCompliance{TFixture}" />.
    /// Default <b>false</b>.
    /// </summary>
    public virtual bool SupportsForeignKeyOnIdentity => false;

    /// <summary>
    /// The exception a store throws from <c>SaveChangesAsync</c> when a write would break a foreign key.
    /// Default <see cref="Exception" />, which every store satisfies; a store that wraps the database's
    /// error in its own type names it here so the suite asserts the type the store actually promises.
    /// </summary>
    public virtual Type ForeignKeyViolationExceptionType => typeof(Exception);

    /// <summary>
    /// Insert rows into an external table this fixture created for
    /// <see cref="DocumentComplianceConfig.ExternalForeignKeys" />, ignoring keys that are already there.
    /// </summary>
    /// <remarks>
    /// Seeding the table is administration of a table the store does not own, so it cannot go through the
    /// document contract. <see cref="CleanDocumentDataAsync" /> need not clear it: the suite only ever adds keys.
    /// </remarks>
    public virtual Task InsertExternalRowsAsync(string tableName, params int[] keys)
        => throw new NotSupportedException(
            $"{GetType().FullName} does not implement InsertExternalRowsAsync, so it cannot run the external-table foreign key facts (jasperfx#1488).");
}
