namespace EventTests;

/// <summary>
///     jasperfx#1341: an exception with an error-reference page reports its message, then a last line pointing at
///     the page. The URL is spelled out rather than read from <c>ExceptionHelpLink</c> so these tests pin the public
///     address too.
/// </summary>
internal static class ErrorReference
{
    public const string Root = "https://shared-libs.jasperfx.net/errors/";

    public static string WithSeeLine(this string message, string page)
        => message + Environment.NewLine + "See " + Root + page;
}
