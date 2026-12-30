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
using Schemata.Common.Integration.Tests.Fixtures;
using Schemata.Common.Json;
using Xunit;

namespace Schemata.Common.Integration.Tests;

[Collection(nameof(TypeDiscoveryCollection))]
public sealed class PolymorphicTypeResolverShould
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
    public async Task First_Resolver_RoundTrips_A_Type_Loaded_During_Discovery(bool warm) {
        var context = new AssemblyLoadContext(null, isCollectible: true);
        try {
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
            var detailName = scope + ".LateDetail";
            var plugin = TypeDiscoveryAssembly.Load(context, scope + ".Plugin", scope, ["Derived"], dependency);
            var timeout = TimeSpan.FromSeconds(10);
            using var publish = new ManualResetEventSlim();
            var loaderSnapshot = new TaskCompletionSource<IEnumerable<Type>>(TaskCreationOptions.RunContinuationsAsynchronously);
            var readerEntered = new TaskCompletionSource<Thread>(TaskCreationOptions.RunContinuationsAsynchronously);
            var observingLoaderSnapshot = false;
            context.Resolving += ResolveDependency;
            var discovery = Task.Run(enumerate);
            Task<(string? Discriminator, Type Type, string Value)>? reader = null;

            try {
                var snapshot = await loaderSnapshot.Task.WaitAsync(timeout);
                Assert.DoesNotContain(snapshot, type => type.Assembly == plugin);
                if (warm) {
                    Assert.Contains(typeof(string), snapshot);
                }

                var derived = LoadLateDetail(context, detailName);
                var original = Assert.IsAssignableFrom<LateContract>(Activator.CreateInstance(derived));
                original.Value = "late";

                if (warm) {
                    var previous = await Task.Run(enumerate).WaitAsync(timeout);
                    Assert.Contains(typeof(string), previous);
                    Assert.DoesNotContain(derived, previous);
                }

                reader = Task.Factory.StartNew(() => {
                    readerEntered.SetResult(Thread.CurrentThread);
                    var options = new JsonSerializerOptions { TypeInfoResolver = getResolver() };
                    var json = JsonSerializer.Serialize(original, options);
                    using var document = JsonDocument.Parse(json);
                    var round = JsonSerializer.Deserialize<LateContract>(json, options);
                    Assert.NotNull(round);
                    return (document.RootElement.GetProperty("@type").GetString(), round.GetType(), round.Value);
                }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
                var thread = await readerEntered.Task.WaitAsync(timeout);
                Assert.True(SpinWait.SpinUntil(() => reader.IsCompleted
                    || (thread.ThreadState & ThreadState.WaitSleepJoin) != 0, timeout));
                Assert.False(reader.IsCompleted);
                publish.Set();

                Assert.Equal((detailName, derived, "late"), await reader.WaitAsync(timeout));
                var published = await discovery.WaitAsync(timeout);
                Assert.Contains(published, type => type.Assembly == plugin && type.Name == "Derived");
            } finally {
                publish.Set();
                try {
                    await discovery.WaitAsync(timeout);
                    if (reader is not null) {
                        await reader.WaitAsync(timeout);
                    }
                } finally {
                    context.Resolving -= ResolveDependency;
                }
            }

            Assembly? ResolveDependency(AssemblyLoadContext sender, AssemblyName name) {
                if (name.Name != dependency) {
                    return null;
                }

                if (observingLoaderSnapshot) {
                    throw new InvalidOperationException("Snapshot enumeration restarted assembly resolution.");
                }

                observingLoaderSnapshot = true;
                try {
                    loaderSnapshot.TrySetResult(enumerate());
                } catch (Exception exception) {
                    loaderSnapshot.TrySetException(exception);
                    throw;
                } finally {
                    observingLoaderSnapshot = false;
                }
                if (!publish.Wait(timeout)) {
                    throw new TimeoutException("Type discovery was not released.");
                }
                return TypeDiscoveryAssembly.Load(sender, dependency, scope, ["Base"]);
            }
        } finally {
            context.Unload();
        }
    }

    private static Type LoadLateDetail(AssemblyLoadContext context, string name) {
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
        return context.LoadFromStream(image).GetType(name, true)!;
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
