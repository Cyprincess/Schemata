using System;

namespace Schemata.Abstractions.Modular;

/// <summary>
///     Assembly-level attribute that names an assembly to load and search for an <see cref="IModule" /> implementation.
/// </summary>
[AttributeUsage(AttributeTargets.Assembly, AllowMultiple = true)]
public sealed class ModuleAttribute : Attribute
{
    /// <summary>
    ///     Declares a module for assembly-level discovery.
    /// </summary>
    /// <param name="name">The assembly name passed to <see cref="System.Reflection.Assembly.Load(string)" />.</param>
    public ModuleAttribute(string name) { Name = name; }

    /// <summary>
    ///     The name of the assembly that contains the module.
    /// </summary>
    public string Name { get; }
}
