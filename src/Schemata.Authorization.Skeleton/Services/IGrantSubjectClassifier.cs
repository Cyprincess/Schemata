using System.Security.Claims;

namespace Schemata.Authorization.Skeleton.Services;

/// <summary>
///     Classifies whether a grant subject represents an end user or an application/service principal,
///     determining whether end-user admission checks (<see cref="ISubjectProvider" />) apply.
/// </summary>
public interface IGrantSubjectClassifier
{
    /// <summary>
    ///     Returns the <see cref="AuthorizationConstants.GrantSubjectKinds" /> value for
    ///     <paramref name="subject" /> under <paramref name="grantType" /> and <paramref name="clientId" />.
    /// </summary>
    string? Classify(string grantType, string? subject, string? clientId, ClaimsPrincipal? principal = null);
}
