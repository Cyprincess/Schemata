#nullable enable

using System;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Authorization.Foundation.Authentication;
using Schemata.Authorization.Skeleton;
using Schemata.Authorization.Skeleton.Exceptions;
using static Schemata.Authorization.Skeleton.AuthorizationConstants;

namespace Schemata.Authorization.Foundation.Services;

internal static class PairwiseSubjectPolicy
{
    internal static bool IsAvailable(IServiceProvider services, SchemataAuthorizationOptions? options) {
        return !string.IsNullOrWhiteSpace(options?.PairwiseSalt)
            && (services.GetService<IServiceProviderIsService>() is { } probe
                ? probe.IsService(typeof(IPairwiseSubjectTranslator))
                : services.GetService<IPairwiseSubjectTranslator>() is not null);
    }

    internal static bool UsesPairwise(string? subjectType, SchemataAuthorizationOptions? options) {
        return (subjectType ?? options?.SubjectType) == SubjectTypes.Pairwise;
    }

    internal static void ValidateRegistration(string? subjectType, IServiceProvider services, SchemataAuthorizationOptions? options) {
        if (UsesPairwise(subjectType, options) && !IsAvailable(services, options)) {
            throw new OAuthException(OAuthErrors.InvalidClientMetadata, AuthorizationResources.INVALID_CLIENT_METADATA);
        }
    }
}
