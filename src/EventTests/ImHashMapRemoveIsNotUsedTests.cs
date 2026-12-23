using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using JasperFx.Core;
using JasperFx.Events;
using Shouldly;

namespace EventTests;

/// <summary>
///     ImHashMap.Remove() can lose other keys than the one it is asked to remove. A daemon that stopped one shard forgot
///     another one that way: it looked like it was running, and never got another event.
/// </summary>
public class ImHashMapRemoveIsNotUsedTests
{
    [Theory]
    [InlineData(typeof(ImHashMapExtensions))]
    [InlineData(typeof(IEvent))]
    public void nothing_calls_it(Type inAssembly)
    {
        using var file = File.OpenRead(inAssembly.Assembly.Location);
        using var assembly = new PEReader(file);
        var metadata = assembly.GetMetadataReader();

        var used = metadata.MemberReferences.Select(metadata.GetMemberReference)
            .Where(x => metadata.GetString(x.Name) == "Remove" && isOfImTools(metadata, x.Parent));

        used.ShouldBeEmpty($"Use {nameof(ImHashMapExtensions)}.{nameof(ImHashMapExtensions.Without)}() instead");
    }

    private static bool isOfImTools(MetadataReader metadata, EntityHandle parent)
    {
        if (parent.Kind == HandleKind.TypeSpecification)
        {
            // A method of the generic type itself: the signature starts with GENERICINST, CLASS and the type
            var signature = metadata.GetBlobReader(metadata.GetTypeSpecification((TypeSpecificationHandle)parent).Signature);
            if (signature.ReadSignatureTypeCode() != SignatureTypeCode.GenericTypeInstance) return false;
            signature.ReadByte();
            parent = signature.ReadTypeHandle();
        }

        return parent.Kind == HandleKind.TypeReference
               && metadata.GetString(metadata.GetTypeReference((TypeReferenceHandle)parent).Namespace) == "ImTools";
    }
}
