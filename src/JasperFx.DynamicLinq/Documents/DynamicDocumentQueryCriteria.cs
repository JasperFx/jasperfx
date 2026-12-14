using System.Diagnostics.CodeAnalysis;
using JasperFx.Linq;

namespace JasperFx.Documents;

/// <summary>
/// Composes <see cref="DocumentQueryOptions.Where" /> / <see cref="DocumentQueryOptions.OrderBy" /> onto a store's own
/// <see cref="IQueryable{T}" /> through <see cref="DynamicQuery" /> (jasperfx#869). The rest of the contract, such as
/// <see cref="DocumentQueryCriteria.IsTranslationFailure" /> and <see cref="DocumentQueryCriteria.Untranslatable" />,
/// is in the core JasperFx package; this half moved here with System.Linq.Dynamic.Core (jasperfx#1417). It is in the
/// <c>JasperFx.Documents</c> namespace, so <c>options.ApplyCriteriaTo(...)</c> reads as it did before the move.
/// </summary>
public static class DynamicDocumentQueryCriteria
{
    /// <summary>
    /// <paramref name="source" /> with <see cref="DocumentQueryOptions.Where" /> and
    /// <see cref="DocumentQueryOptions.OrderBy" /> composed onto it, or <paramref name="source" /> unchanged
    /// when there are none.
    /// </summary>
    /// <param name="options">The query options.</param>
    /// <param name="source">The store's own queryable for the requested type, already scoped to the tenant.</param>
    /// <param name="tieBreaker">
    /// A member appended to a given ordering — the identity, normally — so that rows with equal keys still
    /// page deterministically. Ignored when there is no ordering.
    /// </param>
    /// <param name="policy">The store's policy — its size caps and the shapes it refuses.</param>
    /// <exception cref="DocumentCriteriaNotSupportedException">
    /// The text fails to parse or is refused (carrying <see cref="DocumentCriteriaNotSupportedException.Position" />
    /// for a parse failure), or the process cannot run dynamic code.
    /// </exception>
    [RequiresDynamicCode(DynamicQuery.AotMessage)]
    [RequiresUnreferencedCode(DynamicQuery.AotMessage)]
    public static IQueryable<T> ApplyCriteriaTo<T>(this DocumentQueryOptions options, IQueryable<T> source,
        string? tieBreaker = null, DynamicQueryPolicy? policy = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(source);

        if (!options.HasCriteria())
        {
            return source;
        }

        if (!DocumentQueryCriteria.IsAvailable)
        {
            throw new DocumentCriteriaNotSupportedException(DocumentQueryCriteria.FirstCriterion(options),
                "property predicates and orderings are not available in a Native AOT process: they are translated with runtime code generation. Page without them, or narrow with IdEquals and the metadata filters.");
        }

        var orderBy = string.IsNullOrWhiteSpace(options.OrderBy) || string.IsNullOrWhiteSpace(tieBreaker)
            ? options.OrderBy
            : $"{options.OrderBy}, {tieBreaker}";

        try
        {
            return DynamicQuery.Apply(source, new DynamicQueryText(options.Where, orderBy, options.Arguments), policy);
        }
        catch (DynamicQueryException e)
        {
            throw new DocumentCriteriaNotSupportedException(criterionFor(e.Clause), e.Reason, e)
            {
                Position = e.Position
            };
        }
    }

    private static string criterionFor(DynamicQueryClause clause)
        => clause == DynamicQueryClause.OrderBy ? nameof(DocumentQueryOptions.OrderBy) : nameof(DocumentQueryOptions.Where);
}
