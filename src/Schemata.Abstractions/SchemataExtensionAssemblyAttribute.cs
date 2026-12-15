using System;

namespace Schemata.Abstractions;

/// <summary>Marks a framework extension assembly so default MVC discovery defers to explicit feature registration.</summary>
[AttributeUsage(AttributeTargets.Assembly)]
public sealed class SchemataExtensionAssemblyAttribute : Attribute;
