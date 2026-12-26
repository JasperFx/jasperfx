using System.Reflection;
using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using ImTools;
using JasperFx.Core;
using JasperFx.Events;
using Shouldly;

namespace EventTests;

/// <summary>
///     ImHashMap.Remove() of ImTools 4.0.0 can lose other keys than the one it is asked to remove (dadhi/ImTools#66,
///     jasperfx#1517). A daemon that stopped one shard forgot another one that way: it looked like it was running, and
///     never got another event. Use <c>JasperFx.Core.ImHashMapExtensions.Without()</c> instead.
/// </summary>
/// <remarks>
///     <para>
///         ImTools is a source-only package: its types are compiled into JasperFx.dll. A call from JasperFx itself
///         to <c>ImHashMap.Remove()</c> is therefore a call to a method definition of the same assembly, which never
///         shows up among the assembly's member references. Only JasperFx.Events, which reaches ImTools through
///         JasperFx.dll, gets a member reference. So this test reads the call sites themselves: every
///         <c>call</c>, <c>callvirt</c>, <c>ldftn</c> and the like in every method body, resolved through method
///         definitions, member references and generic method instantiations alike.
///     </para>
///     <para>
///         This is a check on our own source, run as a test. Nothing at runtime reads method bodies.
///     </para>
///     <para>
///         First written by Anne Erdtsieck-Wijnen in jasperfx#1513.
///     </para>
/// </remarks>
public class ImHashMapRemoveIsNotUsedTests
{
    public static IEnumerable<object[]> Assemblies() =>
    [
        [typeof(Cache<,>).Assembly.GetName().Name!],
        [typeof(IEvent).Assembly.GetName().Name!]
    ];

    [Theory]
    [MemberData(nameof(Assemblies))]
    public void nothing_calls_it(string assemblyName)
    {
        var assembly = new[] { typeof(Cache<,>).Assembly, typeof(IEvent).Assembly }
            .Single(x => x.GetName().Name == assemblyName);

        var callers = CallersOfImHashMapRemove(assembly);

        callers.ShouldBeEmpty(
            $"{assemblyName} calls ImTools' ImHashMap.Remove(), which can lose other keys. Use JasperFx.Core.ImHashMapExtensions.Without() instead. Callers:{Environment.NewLine}{string.Join(Environment.NewLine, callers)}");
    }

    [Fact]
    public void the_check_sees_a_call_to_remove()
    {
        // The check is only worth anything if it can see a call. This assembly has one, below.
        CallersOfImHashMapRemove(typeof(ImHashMapRemoveIsNotUsedTests).Assembly)
            .ShouldContain($"{typeof(ImHashMapRemoveIsNotUsedTests).FullName}.{nameof(aCallToRemove)}");
    }

    private static ImHashMap<string, int> aCallToRemove(ImHashMap<string, int> map) => map.Remove("one");

    public static string[] CallersOfImHashMapRemove(Assembly assembly)
    {
        using var file = File.OpenRead(assembly.Location);
        using var pe = new PEReader(file);
        var metadata = pe.GetMetadataReader();

        var callers = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var handle in metadata.MethodDefinitions)
        {
            var method = metadata.GetMethodDefinition(handle);
            if (method.RelativeVirtualAddress == 0) continue;

            // ImTools' own methods call each other; that is not ours to change
            if (isInImTools(metadata, method.GetDeclaringType())) continue;

            var il = pe.GetMethodBody(method.RelativeVirtualAddress).GetILReader();
            foreach (var token in methodTokens(il))
            {
                if (isImHashMapRemove(metadata, MetadataTokens.EntityHandle(token)))
                {
                    callers.Add(describe(metadata, handle));
                }
            }
        }

        return callers.ToArray();
    }

    private static readonly Dictionary<short, OpCode> OpCodesByValue = typeof(OpCodes)
        .GetFields(BindingFlags.Public | BindingFlags.Static)
        .Select(x => (OpCode)x.GetValue(null)!)
        .ToDictionary(x => x.Value);

    private static IEnumerable<int> methodTokens(BlobReader il)
    {
        var tokens = new List<int>();
        while (il.RemainingBytes > 0)
        {
            short value = il.ReadByte();
            if (value == 0xFE) value = unchecked((short)(0xFE00 | il.ReadByte()));
            var opCode = OpCodesByValue[value];

            switch (opCode.OperandType)
            {
                case OperandType.InlineMethod:
                case OperandType.InlineTok:
                    tokens.Add(il.ReadInt32());
                    break;
                case OperandType.InlineSwitch:
                    var count = il.ReadInt32();
                    il.Offset += count * 4;
                    break;
                case OperandType.InlineNone:
                    break;
                case OperandType.ShortInlineBrTarget:
                case OperandType.ShortInlineI:
                case OperandType.ShortInlineVar:
                    il.Offset += 1;
                    break;
                case OperandType.InlineVar:
                    il.Offset += 2;
                    break;
                case OperandType.InlineI8:
                case OperandType.InlineR:
                    il.Offset += 8;
                    break;
                default:
                    il.Offset += 4;
                    break;
            }
        }

        return tokens;
    }

    private static bool isImHashMapRemove(MetadataReader metadata, EntityHandle handle)
    {
        switch (handle.Kind)
        {
            case HandleKind.MethodSpecification:
                return isImHashMapRemove(metadata, metadata.GetMethodSpecification((MethodSpecificationHandle)handle).Method);

            case HandleKind.MethodDefinition:
                var definition = metadata.GetMethodDefinition((MethodDefinitionHandle)handle);
                return metadata.GetString(definition.Name) == "Remove"
                       && isImHashMapType(metadata, definition.GetDeclaringType());

            case HandleKind.MemberReference:
                var reference = metadata.GetMemberReference((MemberReferenceHandle)handle);
                return metadata.GetString(reference.Name) == "Remove"
                       && isImHashMapType(metadata, reference.Parent);

            default:
                return false;
        }
    }

    // ImHashMap (the static class with the extension methods), ImHashMap<K, V> and its nested types
    private static bool isImHashMapType(MetadataReader metadata, EntityHandle type)
    {
        var (ns, name) = outermostName(metadata, type);
        return ns == "ImTools" && name.StartsWith("ImHashMap", StringComparison.Ordinal);
    }

    private static bool isInImTools(MetadataReader metadata, EntityHandle type) => outermostName(metadata, type).Namespace == "ImTools";

    private static (string Namespace, string Name) outermostName(MetadataReader metadata, EntityHandle type)
    {
        while (true)
        {
            switch (type.Kind)
            {
                case HandleKind.TypeDefinition:
                    var definition = metadata.GetTypeDefinition((TypeDefinitionHandle)type);
                    var declaring = definition.GetDeclaringType();
                    if (!declaring.IsNil)
                    {
                        type = declaring;
                        continue;
                    }

                    return (metadata.GetString(definition.Namespace), metadata.GetString(definition.Name));

                case HandleKind.TypeReference:
                    var reference = metadata.GetTypeReference((TypeReferenceHandle)type);
                    if (reference.ResolutionScope.Kind == HandleKind.TypeReference)
                    {
                        type = (EntityHandle)reference.ResolutionScope;
                        continue;
                    }

                    return (metadata.GetString(reference.Namespace), metadata.GetString(reference.Name));

                case HandleKind.TypeSpecification:
                    // A member of a generic type: the signature starts with GENERICINST, CLASS or VALUETYPE, and the type
                    var signature = metadata.GetBlobReader(metadata.GetTypeSpecification((TypeSpecificationHandle)type).Signature);
                    if (signature.ReadSignatureTypeCode() != SignatureTypeCode.GenericTypeInstance) return ("", "");
                    signature.ReadByte();
                    type = signature.ReadTypeHandle();
                    continue;

                default:
                    return ("", "");
            }
        }
    }

    // The type and method as they are in the source: a lambda, a local function or the state machine of an async
    // method is reported as the method it is written in
    private static string describe(MetadataReader metadata, MethodDefinitionHandle handle)
    {
        var method = metadata.GetMethodDefinition(handle);
        var name = metadata.GetString(method.Name);
        var sourceName = writtenIn(name);

        var type = metadata.GetTypeDefinition(method.GetDeclaringType());
        while (true)
        {
            var typeName = metadata.GetString(type.Name);
            var declaring = type.GetDeclaringType();
            if (declaring.IsNil || !typeName.StartsWith('<')) break;

            // a display class or a state machine; <Method>d__3 names the method
            sourceName ??= writtenIn(typeName);
            type = metadata.GetTypeDefinition(declaring);
        }

        var path = new Stack<string>();
        var current = type;
        while (true)
        {
            path.Push(metadata.GetString(current.Name));
            var declaring = current.GetDeclaringType();
            if (declaring.IsNil) break;
            current = metadata.GetTypeDefinition(declaring);
        }

        var ns = metadata.GetString(current.Namespace);
        var typeFullName = (ns.Length == 0 ? "" : ns + ".") + string.Join("+", path);
        return $"{typeFullName}.{sourceName ?? name}";
    }

    private static string? writtenIn(string compilerName)
    {
        if (!compilerName.StartsWith('<')) return null;
        var end = compilerName.IndexOf('>');
        return end > 1 ? compilerName[1..end] : null;
    }
}
