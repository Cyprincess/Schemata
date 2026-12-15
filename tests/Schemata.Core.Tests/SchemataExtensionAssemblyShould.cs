using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions;
using Xunit;

namespace Schemata.Core.Tests;

[Trait("Layer", "Unit")]
public class SchemataExtensionAssemblyShould
{
    [Fact]
    public void Strip_Attributed_Extension_AssemblyParts_And_Preserve_Unattributed_Schemata_Assemblies() {
        var extensionAssembly = AssemblyBuilder.DefineDynamicAssembly(
            new AssemblyName("Vendor.Extension.Fake"),
            AssemblyBuilderAccess.Run,
            [new CustomAttributeBuilder(typeof(SchemataExtensionAssemblyAttribute).GetConstructor([])!, [])]);
        var unattributedSchemataAssembly = typeof(SchemataExtensionAssemblyShould).Assembly;

        var services = new ServiceCollection();
        services.AddMvcCore()
                .ConfigureApplicationPartManager(manager => {
                    manager.ApplicationParts.Add(new AssemblyPart(extensionAssembly));
                    manager.ApplicationParts.Add(new AssemblyPart(unattributedSchemataAssembly));
                });

        services.AddSchemataControllers(_ => { }, _ => { });

        using var provider = services.BuildServiceProvider();
        var parts = provider.GetRequiredService<ApplicationPartManager>()
                            .ApplicationParts
                            .OfType<AssemblyPart>()
                            .Select(part => part.Assembly)
                            .ToList();

        Assert.DoesNotContain(extensionAssembly, parts);
        Assert.Contains(unattributedSchemataAssembly, parts);
    }
}
