namespace Schemata.Abstractions.Entities;

/// <summary>
///     Exposes the canonical name of a resource's structural parent.
/// </summary>
/// <remarks>
///     <para>
///         On a response DTO, resource advisors derive <see cref="Parent" /> from the resource's
///         <see cref="ICanonicalName.CanonicalName" />. For create requests, route parent values
///         take precedence when complete; update requests cannot reparent a resource through the body.
///     </para>
///     <para>
///         A persisted entity can store its structural parent in <see cref="Parent" /> when its
///         canonical template has one parent collection and identifier pair and no separate property for that
///         identifier. For example, a tenant host stores <c>tenants/t1</c> as the parent of
///         <c>tenants/t1/hosts/h1</c>.
///     </para>
///     <para>
///         Ordinary associations can store canonical resource names in their own string reference
///         properties. A reference does not by itself participate in the resource's canonical hierarchy.
///     </para>
/// </remarks>
public interface IChild
{
    /// <summary>
    ///     The parent's relative canonical resource name (see
    ///     <seealso href="https://google.aip.dev/122">AIP-122</seealso>), or <see langword="null" /> when unset.
    /// </summary>
    string? Parent { get; set; }
}
