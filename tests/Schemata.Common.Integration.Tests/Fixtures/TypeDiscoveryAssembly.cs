using System;
using System.IO;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Runtime.Loader;

namespace Schemata.Common.Integration.Tests.Fixtures;

internal static class TypeDiscoveryAssembly
{
    public static Assembly Load(
        AssemblyLoadContext context,
        string              name,
        string              scope,
        string[]            types,
        string?             dependency = null
    ) {
        var metadata = new MetadataBuilder();
        var version = new Version(1, 0, 0, 0);
        metadata.AddModule(0, metadata.GetOrAddString(name + ".dll"), metadata.GetOrAddGuid(Guid.NewGuid()), default, default);
        metadata.AddAssembly(metadata.GetOrAddString(name), version, default, default, 0, AssemblyHashAlgorithm.None);
        var core = typeof(object).Assembly.GetName();
        var coreRef = metadata.AddAssemblyReference(metadata.GetOrAddString(core.Name!), core.Version!, default,
            metadata.GetOrAddBlob(core.GetPublicKeyToken()!), 0, default);
        var objectRef = metadata.AddTypeReference(coreRef, metadata.GetOrAddString("System"), metadata.GetOrAddString("Object"));
        var ns = metadata.GetOrAddString(scope);

        AddType(TypeAttributes.NotPublic, default, "<Module>", default);
        foreach (var type in types) {
            var baseType = objectRef;
            if (dependency is not null && type == types[^1]) {
                var reference = metadata.AddAssemblyReference(metadata.GetOrAddString(dependency), version, default, default, 0, default);
                baseType = metadata.AddTypeReference(reference, ns, metadata.GetOrAddString("Base"));
            }
            AddType(TypeAttributes.Public, ns, type, baseType);
        }

        var pe = new ManagedPEBuilder(PEHeaderBuilder.CreateLibraryHeader(), new MetadataRootBuilder(metadata), new BlobBuilder());
        var image = new BlobBuilder();
        pe.Serialize(image);
        using var stream = new MemoryStream(image.ToArray());
        return context.LoadFromStream(stream);

        void AddType(TypeAttributes attributes, StringHandle typeNamespace, string typeName, EntityHandle baseType) {
            metadata.AddTypeDefinition(attributes, typeNamespace, metadata.GetOrAddString(typeName), baseType,
                MetadataTokens.FieldDefinitionHandle(1), MetadataTokens.MethodDefinitionHandle(1));
        }
    }
}
