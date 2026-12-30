using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Xunit;

namespace Schemata.Common.Tests;

public sealed class AppDomainTypeCacheShould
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
