using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using static Schemata.Common.Tests.Fixtures.TypeDiscoveryAssembly;

namespace Schemata.Common.Tests;

public class AppDomainTypeCacheShould
{
    [Fact]
    public void GetFields_Returns_Only_Public_Instance_Fields() {
        var fields = AppDomainTypeCache.GetFields(typeof(FieldSample));

        Assert.Equal(nameof(FieldSample.Instance), Assert.Single(fields).Key);
    }

    [Fact]
    public void GetProperty_Returns_Null_When_The_Property_Does_Not_Exist() {
        Assert.Null(AppDomainTypeCache.GetProperty(typeof(string), "NoSuchPropertyOnString"));
    }

    [Fact]
    public void Late_Load_Preserves_The_Previous_Snapshot_And_Both_Types_With_The_Same_Name() {
        var context = new AssemblyLoadContext(null);
        var scope = "Plugins.P" + Guid.NewGuid().ToString("N");
        var fullName = scope + ".Sample";
        var beforeLoad = AppDomainTypeCache.GetAllTypes();
        var first = Load(context, scope + ".First", scope, ["Sample"]).GetType(fullName, true)!;
        var second = Load(AssemblyLoadContext.Default, scope + ".Second", scope, ["Sample"]).GetType(fullName, true)!;

        Assert.Same(second, AppDomainTypeCache.GetType(second.AssemblyQualifiedName!));
        Assert.Same(first, AppDomainTypeCache.GetType(first.AssemblyQualifiedName!));
        Assert.Same(first, AppDomainTypeCache.GetType(fullName));

        var afterLoad = AppDomainTypeCache.GetAllTypes();
        Assert.Contains(first, afterLoad);
        Assert.Contains(second, afterLoad);
        Assert.DoesNotContain(beforeLoad, type => type.FullName == fullName);
    }

    [Fact]
    public void GetProperties_NewShadowedMember_SelectsMostDerived() {
        var properties = AppDomainTypeCache.GetProperties(typeof(DerivedMetadata));

        var property = properties["Value"];
        Assert.Equal(typeof(DerivedMetadata), property.DeclaringType);
        Assert.Equal(typeof(int), property.PropertyType);
    }

    [Fact]
    public void GetFields_NewShadowedMember_SelectsMostDerived() {
        var fields = AppDomainTypeCache.GetFields(typeof(DerivedFieldMetadata));

        var field = fields["Value"];
        Assert.Equal(typeof(DerivedFieldMetadata), field.DeclaringType);
        Assert.Equal(typeof(int), field.FieldType);
    }

    [Fact]
    public void Instance_Property_Metadata_Excludes_Indexers() {
        var type = typeof(IndexedMetadata);

        Assert.Equal(nameof(IndexedMetadata.Value), Assert.Single(AppDomainTypeCache.GetProperties(type)).Key);
        Assert.Equal(nameof(IndexedMetadata.Value), Assert.Single(AppDomainTypeCache.GetWritableProperties(type)).Name);
        Assert.Null(AppDomainTypeCache.GetMember(type, "Item"));
    }

    [Fact]
    public void Instance_Member_Lookup_Is_Exact_And_Prefers_Properties_Over_Fields() {
        var type = typeof(PropertyAndField);

        Assert.Equal("base", AppDomainTypeCache.GetField(type, nameof(PropertyAndField.Value))?.GetValue(new PropertyAndField()));
        Assert.Equal(34, Assert.IsAssignableFrom<PropertyInfo>(
            AppDomainTypeCache.GetMember(type, nameof(PropertyAndField.Value))).GetValue(new PropertyAndField()));
        Assert.Equal(56, Assert.IsAssignableFrom<FieldInfo>(
            AppDomainTypeCache.GetMember(type, nameof(PropertyAndField.Other))).GetValue(new PropertyAndField()));
        Assert.Null(AppDomainTypeCache.GetMember(type, "value"));
        Assert.Equal(typeof(DerivedFieldMetadata),
            AppDomainTypeCache.GetField(typeof(DerivedFieldMetadata), nameof(DerivedFieldMetadata.Value))?.DeclaringType);
    }

    [Fact]
    public void Instance_Properties_Are_Accessible_Through_A_Derived_Interface() {
        var property = AppDomainTypeCache.GetProperty(typeof(IChildMetadata), nameof(IRootMetadata.Label));

        Assert.Equal("label", property?.GetValue(new InterfaceMetadata()));
    }

    [Fact]
    public void Static_Property_Lookup_Resolves_The_Base_Class_And_Ancestor_Interface() {
        Assert.Equal("class", AppDomainTypeCache.GetStaticProperty(typeof(DerivedMetadata), "Code")?.GetValue(null));
        Assert.Equal("interface", AppDomainTypeCache.GetStaticProperty(typeof(IChildMetadata), "Code")?.GetValue(null));
        Assert.Null(AppDomainTypeCache.GetStaticProperty(typeof(DerivedMetadata), nameof(DerivedMetadata.Value)));
    }

    [Fact]
    public void Callers_Cannot_Mutate_Returned_Metadata() {
        var type = typeof(DerivedMetadata);
        AssertReadOnly(AppDomainTypeCache.GetProperties(type));
        AssertReadOnly(AppDomainTypeCache.GetFields(typeof(FieldSample)));
        AssertReadOnly(AppDomainTypeCache.GetWritableProperties(type));
        AssertReadOnly(AppDomainTypeCache.GetAllTypes());
    }

    [Fact]
    public void Missing_Dependency_Does_Not_Publish_An_Incomplete_Assembly_And_Can_Be_Retried() {
        var context = new AssemblyLoadContext(null);
        var scope = "Plugins.P" + Guid.NewGuid().ToString("N");
        var dependency = scope + ".Dependency";
        var plugin = Load(context, scope + ".Plugin", scope, ["Ready", "Derived"], dependency);

        var incomplete = AppDomainTypeCache.GetAllTypes();

        Assert.DoesNotContain(incomplete, type => type.Assembly == plugin);

        Load(context, dependency, scope, ["Base"]);

        var complete = AppDomainTypeCache.GetAllTypes();
        Assert.Contains(plugin.GetType(scope + ".Ready", true)!, complete);
        Assert.Contains(plugin.GetType(scope + ".Derived", true)!, complete);
    }

    [Fact]
    public void Qualified_Lookups_Succeed_Even_When_Unrelated_Discovery_Fails() {
        var context = new AssemblyLoadContext(null);
        var scope = "Plugins.P" + Guid.NewGuid().ToString("N");
        var dependency = scope + ".Dependency";
        Load(context, scope + ".Broken", scope, ["Derived"], dependency);
        var ready = Load(AssemblyLoadContext.Default, scope + ".Ready", scope, ["Ready"])
            .GetType(scope + ".Ready", true)!;
        context.Resolving += FailDependency;
        try {
            var qualified = ready.AssemblyQualifiedName!;

            Assert.Same(ready, AppDomainTypeCache.GetType(qualified));
            Assert.Same(ready, AppDomainTypeCache.GetType(qualified));
            Assert.Throws<FileLoadException>(() => AppDomainTypeCache.GetAllTypes());
        } finally {
            context.Resolving -= FailDependency;
            Load(context, dependency, scope, ["Base"]);
        }

        Assembly? FailDependency(AssemblyLoadContext _, AssemblyName name) {
            return name.Name == dependency
                ? throw new FileLoadException("The plugin dependency could not be loaded.", dependency)
                : null;
        }
    }

    [Fact]
    public void Qualified_Lookup_Caches_The_Bare_Name_While_The_Assembly_Is_Incomplete() {
        var context = AssemblyLoadContext.Default;
        var scope = "Plugins.P" + Guid.NewGuid().ToString("N");
        var dependency = scope + ".Dependency";
        var plugin = Load(context, scope + ".Plugin", scope, ["Ready", "Derived"], dependency);
        try {
            var ready = plugin.GetType(scope + ".Ready", true)!;

            Assert.Same(ready, AppDomainTypeCache.GetType(ready.AssemblyQualifiedName!));
            Assert.Same(ready, AppDomainTypeCache.GetType(ready.FullName!));
            Assert.Same(ready, AppDomainTypeCache.GetType(ready.AssemblyQualifiedName!));
            Assert.DoesNotContain(AppDomainTypeCache.GetAllTypes(), type => type.Assembly == plugin);
        } finally {
            Load(context, dependency, scope, ["Base"]);
        }
    }

    [Fact]
    public async Task Readers_See_A_Complete_Snapshot_While_Discovery_Loads_A_Dependency() {
        var seed = AppDomainTypeCache.GetAllTypes();
        var context = new AssemblyLoadContext(null);
        var scope = "Plugins.P" + Guid.NewGuid().ToString("N");
        var dependency = scope + ".Dependency";
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        context.Resolving += ResolveDependency;
        var plugin = Load(context, scope + ".Plugin", scope, ["Ready", "Derived"], dependency);
        var indexing = Task.Run(AppDomainTypeCache.GetAllTypes);
        try {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));

            var during = await Task.Run(AppDomainTypeCache.GetAllTypes).WaitAsync(TimeSpan.FromSeconds(10));

            Assert.DoesNotContain(during, type => type.Assembly == plugin);
            Assert.Contains(typeof(string), during);
        } finally {
            release.Set();
            await indexing;
            context.Resolving -= ResolveDependency;
        }

        var published = await indexing;
        var ready = plugin.GetType(scope + ".Ready", true)!;
        var derived = plugin.GetType(scope + ".Derived", true)!;

        Assert.Contains(ready, published);
        Assert.Contains(derived, published);
        Assert.Contains(published, type => type.FullName == scope + ".Base");
        Assert.Contains(derived, AppDomainTypeCache.GetAllTypes());
        Assert.DoesNotContain(seed, type => type.Assembly == plugin);

        Assembly? ResolveDependency(AssemblyLoadContext sender, AssemblyName name) {
            if (name.Name != dependency) {
                return null;
            }

            var assembly = Load(sender, dependency, scope, ["Base"]);
            entered.SetResult();
            if (!release.Wait(TimeSpan.FromSeconds(20))) {
                throw new TimeoutException("The concurrent snapshot reader did not finish.");
            }

            return assembly;
        }
    }

    private static void AssertReadOnly<T>(IEnumerable<T> values) {
        if (values is ICollection<T> collection) {
            var first = values.First();
            Assert.Throws<NotSupportedException>(() => collection.Clear());
            if (collection is IList<T> list) {
                Assert.Throws<NotSupportedException>(() => list[0] = default!);
            }
            Assert.Equal(first, values.First());
        }
    }

    private class BaseMetadata
    {
        public string Value { get; set; } = "base";

        public static string Code => "class";
    }

    private sealed class DerivedMetadata : BaseMetadata
    {
        public new int Value { get; set; }
    }

    private class BaseFieldMetadata
    {
        public string Value = "base";
    }

    private sealed class DerivedFieldMetadata : BaseFieldMetadata
    {
        public new int Value = 1;
    }

    private sealed class IndexedMetadata
    {
        public int Value { get; set; }

        public int this[int index] { get => index; set => Value = value; }
    }

    private sealed class PropertyAndField : BaseFieldMetadata
    {
        public new int Value => 34;

        public int Other = 56;
    }

    private interface IRootMetadata
    {
        static string Code => "interface";

        string Label { get; }
    }

    private interface IMiddleMetadata : IRootMetadata
    {
    }

    private interface IChildMetadata : IMiddleMetadata
    {
    }

    private sealed class InterfaceMetadata : IChildMetadata
    {
        public string Label => "label";
    }

    private sealed class FieldSample
    {
        public static int Static = 0;

        public int Instance = 0;
    }
}
