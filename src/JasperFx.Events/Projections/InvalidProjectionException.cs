using JasperFx.Core;
using JasperFx.Core.Reflection;
using JasperFx.Events.Internals;

namespace JasperFx.Events.Projections;

/// <summary>
///     Thrown when any configuration rules for an active projection are violated and the projection is invalid
/// </summary>
public class InvalidProjectionException: Exception
{
    public InvalidProjectionException(string message): base(message)
    {
        HelpLink = ErrorReferencePage;
    }

    public InvalidProjectionException(object projection, IEnumerable<MethodSlot> invalidMethods): base(
        ToMessage(projection, invalidMethods))
    {
        InvalidMethods = invalidMethods.ToArray();
        HelpLink = ErrorReferencePage;
    }

    public InvalidProjectionException(string[] messages): base(messages.Join(System.Environment.NewLine))
    {
        InvalidMethods = [];
        HelpLink = ErrorReferencePage;
    }

    private const string ErrorReferencePage = ExceptionHelpLink.JasperFxErrorReference + "invalid-projection-exception";

    /// <summary>
    ///     The message, with a last line pointing at this exception's error-reference page (jasperfx#1341).
    /// </summary>
    public override string Message => ExceptionHelpLink.AppendTo(base.Message, HelpLink);

    public MethodSlot[]? InvalidMethods { get; }

    private static string ToMessage(object projection, IEnumerable<MethodSlot> invalidMethods)
    {
        var writer = new StringWriter();
        writer.WriteLine($"Projection {projection.GetType().FullNameInCode()} has validation errors:");
        foreach (var slot in invalidMethods)
        {
            writer.WriteLine(slot.Signature());
            foreach (var error in slot.Errors) writer.WriteLine(" - " + error);
        }

        return writer.ToString();
    }
}
