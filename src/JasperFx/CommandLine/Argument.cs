using System.Globalization;
using System.Reflection;
using JasperFx.CommandLine.Internal.Conversion;
using JasperFx.CommandLine.Parsing;
using JasperFx.Core;
using JasperFx.Core.Reflection;

namespace JasperFx.CommandLine;

public class Argument : TokenHandlerBase
{
    private readonly MemberInfo? _member;
    protected Func<string, object> _converter;
    private bool _isLatched;
    private readonly Type? _memberType;

    public Argument(MemberInfo member, Conversions conversions) : base(member)
    {
        _member = member;
        _memberType = member.GetMemberType()!;
        _converter = conversions.FindConverter(_memberType)!;
    }

    /// <summary>
    /// Constructor for source-generated argument handlers that don't need MemberInfo.
    /// </summary>
    protected Argument(string memberName, string description) : base(memberName, description)
    {
        _converter = null!; // Subclass provides its own conversion
    }

    public override bool Handle(object input, Queue<string> tokens)
    {
        if (_isLatched)
        {
            return false;
        }

        if (tokens.NextIsFlag())
        {
            if (_memberType!.IsNumeric())
            {
                if (!decimal.TryParse(tokens.Peek(), NumberStyles.Number, CultureInfo.InvariantCulture, out _))
                {
                    return false;
                }
            }
            else
            {
                return false;
            }
        }

        var value = _converter(tokens.Dequeue());
        setValue(input, value);

        _isLatched = true;

        return true;
    }

    public override string ToUsageDescription()
    {
        var memberType = _member!.GetMemberType()!;
        if (memberType.GetTypeInfo().IsEnum)
        {
            return EnumerationConversion.Describe(memberType);
        }

        return $"<{_member.Name.ToLowerInvariant()}>";
    }
}