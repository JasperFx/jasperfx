namespace JasperFx;

/// <summary>
///     The Critter Stack convention for pointing an exception at its public error-reference page
///     (jasperfx#1341). The page explains the problem and the fix; the exception carries the link in
///     <see cref="Exception.HelpLink" /> and as the last line of its message, so a log line, a dead
///     letter or a test failure that keeps nothing but the message still says where to look.
/// </summary>
/// <remarks>
///     <para>
///         Public rather than internal-visible because every Critter Stack library (Wolverine, Marten,
///         Polecat, Fisher, Bobcat) adopts the same convention for its own exceptions, and one shared,
///         tested implementation keeps the line identical everywhere.
///     </para>
///     <para>
///         The pattern for an exception type: set <see cref="Exception.HelpLink" /> in its constructor, and
///         override <see cref="Exception.Message" /> through <see cref="AppendTo" />.
///         <code>
///         public class StreamLockedException : ConcurrencyException
///         {
///             public StreamLockedException(object streamId, Exception? inner) : base(...)
///             {
///                 HelpLink = ExceptionHelpLink.JasperFxErrorReference + "stream-locked-exception";
///             }
///
///             public override string Message => ExceptionHelpLink.AppendTo(base.Message, HelpLink);
///         }
///         </code>
///         Reading <see cref="Exception.HelpLink" /> when <see cref="Exception.Message" /> is read, rather than
///         baking the line into the message at construction, lets a subclass point at its own page by setting
///         <see cref="Exception.HelpLink" /> after its base constructor ran, and covers every constructor,
///         including the protected message-overriding ones a store subclass uses. A subclass that inherits the
///         override doesn't repeat it; <see cref="AppendTo" /> never appends the same line twice anyway.
///     </para>
/// </remarks>
public static class ExceptionHelpLink
{
    /// <summary>
    ///     Root of the JasperFx error reference. Each page is the exception type's name in kebab case,
    ///     e.g. <c>stream-locked-exception</c>.
    /// </summary>
    public const string JasperFxErrorReference = "https://shared-libs.jasperfx.net/errors/";

    /// <summary>
    ///     The line appended to an exception's message: <c>See {helpLink}</c>.
    /// </summary>
    public static string SeeLine(string helpLink) => "See " + helpLink;

    /// <summary>
    ///     <paramref name="message" /> with <see cref="SeeLine" /> appended as its last line. Returns the
    ///     message unchanged when <paramref name="helpLink" /> is null or empty, or when the message already
    ///     ends with that line.
    /// </summary>
    public static string AppendTo(string? message, string? helpLink)
    {
        message ??= string.Empty;
        if (string.IsNullOrEmpty(helpLink)) return message;

        var line = SeeLine(helpLink);
        if (message.EndsWith(line, StringComparison.Ordinal)) return message;

        return message.Length == 0 ? line : message.TrimEnd() + System.Environment.NewLine + line;
    }
}
