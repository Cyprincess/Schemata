using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Threading;
using System.Threading.Tasks;
using Schemata.Abstractions.Json;
using Schemata.Common;
using Schemata.Common.Tests.Fixtures;
using Schemata.Core.Json;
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

    [Fact]
    public async Task Cold_Singleton_Waits_For_Initial_Discovery_And_Retains_Derived_Type() {
        var context = new AssemblyLoadContext(null);
        var common = context.LoadFromAssemblyPath(typeof(AppDomainTypeCache).Assembly.Location);
        var core = context.LoadFromAssemblyPath(typeof(PolymorphicTypeResolver).Assembly.Location);
        var enumerate = common.GetType(typeof(AppDomainTypeCache).FullName!, true)!
                              .GetMethod(nameof(AppDomainTypeCache.GetAllTypes))!
                              .CreateDelegate<Func<IEnumerable<Type>>>();
        var getResolver = core.GetType(typeof(PolymorphicTypeResolver).FullName!, true)!
                              .GetProperty(nameof(PolymorphicTypeResolver.Instance))!.GetMethod!
                              .CreateDelegate<Func<IJsonTypeInfoResolver>>();
        var scope = "Plugins.P" + Guid.NewGuid().ToString("N");
        var dependency = scope + ".Dependency";
        var plugin = TypeDiscoveryAssembly.Load(context, scope + ".Plugin", scope, ["Derived"], dependency);
        var timeout = TimeSpan.FromSeconds(10);
        using var release = new ManualResetEventSlim();
        var loaderEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        context.Resolving += ResolveDependency;

        var discovery = Task.Run(enumerate);
        Task<string>? serialize = null;
        try {
            await loaderEntered.Task.WaitAsync(timeout);
            var readerStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            serialize = Task.Factory.StartNew(() => {
                readerStarted.SetResult();
                var options = new JsonSerializerOptions { TypeInfoResolver = getResolver() };
                return JsonSerializer.Serialize<ProbeContract>(new ProbeDetail { Value = "cold" }, options);
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            await readerStarted.Task.WaitAsync(timeout);

            Assert.NotSame(serialize, await Task.WhenAny(serialize, Task.Delay(TimeSpan.FromSeconds(1))));
        } finally {
            release.Set();
            await discovery.WaitAsync(timeout);
            context.Resolving -= ResolveDependency;
        }

        var json = await serialize.WaitAsync(timeout);
        Assert.Contains("\"@type\":\"quality-probe\"", json);
        Assert.Contains("\"Value\":\"cold\"", json);

        Assembly? ResolveDependency(AssemblyLoadContext sender, AssemblyName name) {
            if (name.Name != dependency) {
                return null;
            }

            Assert.DoesNotContain(enumerate(), type => type.Assembly == plugin);
            loaderEntered.SetResult();
            if (!release.Wait(timeout)) {
                throw new TimeoutException("Initial discovery was not released.");
            }

            return TypeDiscoveryAssembly.Load(sender, dependency, scope, ["Base"]);
        }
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
