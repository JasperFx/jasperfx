using System.Runtime.CompilerServices;

namespace JasperFx.Documents;

/// <summary>
/// The store-neutral half of applying <see cref="DocumentQueryOptions.Where" /> / <see cref="DocumentQueryOptions.OrderBy" />
/// to a store's own <see cref="IQueryable{T}" /> (jasperfx#869): whether there are criteria, whether this process can
/// apply them, and turning a provider's refusal into the contract's <see cref="DocumentCriteriaNotSupportedException" />.
/// </summary>
/// <remarks>
/// <para>
/// Composing the text onto the queryable, <c>ApplyCriteriaTo</c>, lives in the <c>JasperFx.DynamicLinq</c> package
/// (jasperfx#1417), because it is built on System.Linq.Dynamic.Core and Native AOT applications should not carry that.
/// Its extension class is in this namespace, so <c>options.ApplyCriteriaTo(...)</c> compiles unchanged once the
/// package is referenced. The intended shape inside <see cref="IDocumentStoreDiagnostics.QueryDocumentsAsync" />:
/// </para>
/// <code>
/// var queryable = options.ApplyCriteriaTo(session.Query&lt;T&gt;(), tieBreaker: "Id", policy: MyStorePolicy);
/// try
/// {
///     total = await queryable.CountAsync(token);
///     page  = await queryable.Skip(...).Take(...).ToListAsync(token);
/// }
/// catch (Exception e) when (DocumentQueryCriteria.IsTranslationFailure(e))
/// {
///     throw options.Untranslatable(e);
/// }
/// </code>
/// <para>
/// Parse failures and allow-list refusals are thrown by <c>ApplyCriteriaTo</c>; a shape the provider cannot translate
/// only fails when the query runs, which is what <see cref="Untranslatable" /> is for. Either way the console gets a
/// refusal rather than an unfiltered page.
/// </para>
/// </remarks>
public static class DocumentQueryCriteria
{
    /// <summary>Whether <paramref name="options" /> carries a predicate or an ordering.</summary>
    public static bool HasCriteria(this DocumentQueryOptions options)
        => !string.IsNullOrWhiteSpace(options.Where) || !string.IsNullOrWhiteSpace(options.OrderBy);

    /// <summary>
    /// Whether text criteria can be applied in this process at all. False under Native AOT, where
    /// <c>ApplyCriteriaTo</c> refuses rather than trying.
    /// </summary>
    public static bool IsAvailable => RuntimeFeature.IsDynamicCodeSupported;

    /// <summary>
    /// The refusal to throw when the store's provider could not translate the composed criteria — called
    /// from a <c>catch</c> around the query's execution.
    /// </summary>
    public static DocumentCriteriaNotSupportedException Untranslatable(this DocumentQueryOptions options,
        Exception providerFailure)
    {
        ArgumentNullException.ThrowIfNull(providerFailure);
        return new DocumentCriteriaNotSupportedException(FirstCriterion(options),
            $"this store cannot translate it: {providerFailure.Message}", providerFailure);
    }

    /// <summary>
    /// Whether an exception thrown while <em>running</em> a criteria-bearing query is the provider refusing a
    /// shape — as opposed to the database being down, a timeout, or cancellation, which must propagate as
    /// themselves.
    /// </summary>
    public static bool IsTranslationFailure(Exception e)
        => e is BadLinqExpressionException or NotSupportedException or NotImplementedException
               or InvalidOperationException or ArgumentException or InvalidCastException or FormatException
           && e is not OperationCanceledException and not ObjectDisposedException;

    // The criterion a refusal of the whole of the options is reported against. Internal, shared with
    // JasperFx.DynamicLinq's ApplyCriteriaTo through InternalsVisibleTo.
    internal static string FirstCriterion(DocumentQueryOptions options)
        => string.IsNullOrWhiteSpace(options.Where) ? nameof(DocumentQueryOptions.OrderBy) : nameof(DocumentQueryOptions.Where);
}
