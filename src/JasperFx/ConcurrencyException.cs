using System.Runtime.Serialization;
using JasperFx.Core.Reflection;

namespace JasperFx;

/// <summary>
/// Thrown when an optimistic concurrency check fails, such as a stale document revision or an unexpected
/// stream version. <c>JasperFx.Events.StreamLockedException</c> derives from this type as of 3.0, so
/// catching it also catches a stream lock timeout, which is the same retryable conflict.
/// </summary>
public class ConcurrencyException: Exception
{
    public static string ToMessage(Type docType, object id)
    {
        var message = $"Optimistic concurrency check failed for {docType.FullName} #{id}";
        if (docType.CanBeCastTo<IRevisioned>())
        {
            message +=
                $". For documents of type {typeof(IRevisioned).FullNameInCode()}, JasperFx uses the current value of {nameof(IRevisioned)}.{nameof(IRevisioned.Version)} as the revision when a document storage operation is requested. You may need to explicitly call IDocumentSession.UpdateRevision() instead, or set the expected version correctly on the document itself";
        }
        else if (docType.CanBeCastTo<ILongVersioned>())
        {
            message +=
                $". For documents of type {typeof(ILongVersioned).FullNameInCode()}, JasperFx uses the current value of {nameof(ILongVersioned)}.{nameof(ILongVersioned.Version)} as the revision when a document storage operation is requested. You may need to explicitly call IDocumentSession.UpdateRevision() instead, or set the expected version correctly on the document itself";
        }

        return message;
    }

    
    public ConcurrencyException(Type docType, object id): base(ToMessage(docType, id))
    {
        HelpLink = ErrorReferencePage;
        DocType = docType.FullName!;
        Id = id;
    }

    public ConcurrencyException(string message, Type? docType, object id): base(message)
    {
        HelpLink = ErrorReferencePage;
        DocType = docType?.FullName!;
        Id = id;
    }

    #nullable disable // pain
    public ConcurrencyException(string message) : base(message)
    {
        HelpLink = ErrorReferencePage;
    }

    /// <summary>
    /// Use when a store detects the concurrency violation through its own exception (say, a CosmosDB 412
    /// Precondition Failed) and needs to keep that exception attached, so error handling policies and logs
    /// can still see what the database actually said.
    /// </summary>
    public ConcurrencyException(string message, Exception innerException) : base(message, innerException)
    {
        HelpLink = ErrorReferencePage;
    }

    // A subclass with a page of its own sets HelpLink again in its constructor; one that doesn't (a store's
    // document concurrency subclass, say) links to this page, which covers the whole family.
    private const string ErrorReferencePage = ExceptionHelpLink.JasperFxErrorReference + "concurrency-exception";

    /// <summary>
    ///     The message, with a last line pointing at this exception's error-reference page (jasperfx#1341).
    /// </summary>
    public override string Message => ExceptionHelpLink.AppendTo(base.Message, HelpLink);

    public string DocType { get; set; }
    public object Id { get; set; }
}
