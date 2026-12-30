using System.Security.Claims;

namespace Schemata.Push.Skeleton;

/// <summary>
///     Selects the owner canonical name that the authenticated caller may manage. A host may
///     resolve a delegated owner from trusted caller context; control requests do not carry an owner.
/// </summary>
public interface IPushOwnerResolver
{
    /// <summary>Returns the owner canonical name for <paramref name="principal" />.</summary>
    /// <param name="principal">The authenticated caller, or <see langword="null" /> when anonymous.</param>
    /// <returns>
    ///     The owner canonical name, or <see langword="null" /> when no owner can be derived; the
    ///     control surfaces reject the call in that case.
    /// </returns>
    string? Resolve(ClaimsPrincipal? principal);
}
