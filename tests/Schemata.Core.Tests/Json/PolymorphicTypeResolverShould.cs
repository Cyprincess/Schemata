using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.Loader;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Threading;
using System.Threading.Tasks;
using Schemata.Abstractions.Json;
using Schemata.Common;
using Schemata.Common.Json;
using Schemata.Common.Tests.Fixtures;
using Xunit;

namespace Schemata.Core.Tests.Json;

public class PolymorphicTypeResolverShould
{
    [Fact]
    public void RoundTrip_Discovered_Derived_Type_Preserves_Discriminator_And_Value() {
        var options = new JsonSerializerOptions { TypeInfoResolver = PolymorphicTypeResolver.Instance };
        ProbeContract value = new ProbeDetail { Value = "snapshot" };

        var json = JsonSerializer.Serialize(value, options);
        var round = JsonSerializer.Deserialize<ProbeContract>(json, options);

        Assert.Contains("\"@type\":\"quality-probe\"", json);
        var detail = Assert.IsType<ProbeDetail>(round);
        Assert.Equal("snapshot", detail.Value);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Layer", "Integration")]
    public async Task First_Resolver_RoundTrips_A_Type_Loaded_During_Discovery(bool warm) {
        var context = new AssemblyLoadContext(null);
        var common = context.LoadFromAssemblyPath(typeof(AppDomainTypeCache).Assembly.Location);
        var enumerate = common.GetType(typeof(AppDomainTypeCache).FullName!, true)!
                              .GetMethod(nameof(AppDomainTypeCache.GetAllTypes))!
                              .CreateDelegate<Func<IEnumerable<Type>>>();
        var getResolver = common.GetType(typeof(PolymorphicTypeResolver).FullName!, true)!
                                .GetProperty(nameof(PolymorphicTypeResolver.Instance))!.GetMethod!
                                .CreateDelegate<Func<IJsonTypeInfoResolver>>();
        if (warm) {
            Assert.Contains(typeof(string), enumerate());
        }
        var scope = "Plugins.P" + Guid.NewGuid().ToString("N");
        var dependency = scope + ".Dependency";
        var plugin = TypeDiscoveryAssembly.Load(context, scope + ".Plugin", scope, ["Derived"], dependency);
        var timeout = TimeSpan.FromSeconds(10);
        using var release = new ManualResetEventSlim();
        var loaderEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        context.Resolving += ResolveDependency;

        var detailName = scope + ".LateDetail";
        var discovery = Task.Run(enumerate);
        Task<(string Discriminator, string Value)>? roundTrip = null;
        try {
            await loaderEntered.Task.WaitAsync(timeout);

            var derived = LoadLateDetail(detailName);
            var original = Assert.IsAssignableFrom<LateContract>(Activator.CreateInstance(derived));
            original.Value = "late";

            if (warm) {
                var preceding = await Task.Run(enumerate).WaitAsync(timeout);
                Assert.Contains(typeof(string), preceding);
                Assert.DoesNotContain(derived, preceding);
            }

            var readerStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            roundTrip = Task.Factory.StartNew(() => {
                readerStarted.SetResult();
                var options = new JsonSerializerOptions { TypeInfoResolver = getResolver() };
                var json = JsonSerializer.Serialize(original, options);
                using var document = JsonDocument.Parse(json);
                var discriminator = document.RootElement.GetProperty("@type").GetString()!;
                var result = Assert.IsAssignableFrom<LateContract>(JsonSerializer.Deserialize<LateContract>(json, options));
                Assert.IsType(derived, result);
                return (discriminator, result.Value);
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            await readerStarted.Task.WaitAsync(timeout);

            Assert.NotSame(roundTrip, await Task.WhenAny(roundTrip, Task.Delay(TimeSpan.FromSeconds(1))));
        } finally {
            release.Set();
            context.Resolving -= ResolveDependency;
            await discovery.WaitAsync(timeout);
        }

        Assert.Equal((detailName, "late"), await roundTrip.WaitAsync(timeout));

        Assembly? ResolveDependency(AssemblyLoadContext sender, AssemblyName name) {
            if (name.Name != dependency) {
                return null;
            }

            Assert.DoesNotContain(enumerate(), type => type.Assembly == plugin);
            loaderEntered.SetResult();
            if (!release.Wait(timeout)) {
                throw new TimeoutException("Type discovery was not released.");
            }

            return TypeDiscoveryAssembly.Load(sender, dependency, scope, ["Base"]);
        }
    }

    private static Type LoadLateDetail(string name) {
        var builder = new PersistedAssemblyBuilder(new AssemblyName(name), typeof(object).Assembly);
        var module = builder.DefineDynamicModule(name);
        var type = module.DefineType(name, TypeAttributes.Public | TypeAttributes.Sealed, typeof(LateContract));
        type.SetCustomAttribute(new CustomAttributeBuilder(
            typeof(PolymorphicAttribute).GetConstructor([typeof(Type)])!, [typeof(LateContract)],
            [typeof(PolymorphicAttribute).GetProperty(nameof(PolymorphicAttribute.Name))!], [name]));
        type.DefineDefaultConstructor(MethodAttributes.Public);
        type.CreateType();

        using var image = new MemoryStream();
        builder.Save(image);
        image.Position = 0;
        return AssemblyLoadContext.Default.LoadFromStream(image).GetType(name, true)!;
    }

    public class LateContract
    {
        public string Value { get; set; } = string.Empty;
    }

    public interface ProbeContract
    {
        string Value { get; }
    }

    [Polymorphic(typeof(ProbeContract), Name = "quality-probe")]
    public sealed class ProbeDetail : ProbeContract
    {
        public string Value { get; set; } = string.Empty;
    }
}
