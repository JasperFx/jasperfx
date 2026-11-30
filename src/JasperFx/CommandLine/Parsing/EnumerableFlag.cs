using System.Collections;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.CompilerServices;
using JasperFx.CommandLine.Internal.Conversion;
using JasperFx.Core.Reflection;

namespace JasperFx.CommandLine.Parsing;

public class EnumerableFlag : Flag
{
    private readonly MemberInfo _member;

    // The values each input has taken from this flag so far, so a repeated flag (--tag a --tag b)
    // adds to what its earlier occurrences gave rather than replacing it. Keyed on the input object,
    // not read back off the member, so a member's default value is still replaced by the first one.
    private readonly ConditionalWeakTable<object, IList> _taken = new();

    public EnumerableFlag(MemberInfo member, Conversions conversions)
        : base(member, member.GetMemberType()!.DetermineElementType()!, conversions)
    {
        _member = member;
    }

    [UnconditionalSuppressMessage("Trimming", "IL2026:RequiresUnreferencedCode",
        Justification = "Reachable only through InputParser.BuildHandler, which carries RequiresUnreferencedCode + RequiresDynamicCode and is itself reached from the annotated CommandFactory.BuildRun / RegisterCommand entry points. The List<elementType> closure is intrinsic and the trimmer keeps the closed generic when List<T> is preserved.")]
    [UnconditionalSuppressMessage("AOT", "IL3050:RequiresDynamicCode",
        Justification = "Same as IL2026 — the CloseAndBuildAs call closes List<elementType> via MakeGenericType, which AOT consumers see through the annotated entry points.")]
    public override bool Handle(object input, Queue<string> tokens)
    {
        var wasHandled = false;

        if (tokens.NextIsFlagFor(_member))
        {
            if (!_taken.TryGetValue(input, out var list))
            {
                var elementType = _member.GetMemberType()!.DetermineElementType()!;
                list = typeof(List<>).CloseAndBuildAs<IList>(elementType);
                _taken.Add(input, list);
            }

            var flag = tokens.Dequeue();
            while (tokens.Count > 0 && !tokens.NextIsFlag())
            {
                var value = Converter(tokens.Dequeue());
                list.Add(value);

                wasHandled = true;
            }

            if (!wasHandled)
            {
                throw new InvalidUsageException($"No values specified for flag {flag}.");
            }

            setEnumerableValue(input, list);
        }

        return wasHandled;
    }

    public override string ToUsageDescription()
    {
        var flagAliases = InputParser.ToFlagAliases(_member);

        var name = InputParser.RemoveFlagSuffix(_member.Name).ToLowerInvariant();
        return $"[{flagAliases} <{name}1 {name}2 {name}3 ...>]";
    }
}