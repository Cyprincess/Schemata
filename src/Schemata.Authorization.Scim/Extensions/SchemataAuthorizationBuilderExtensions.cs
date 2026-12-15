using System;
using Schemata.Authorization.Foundation;
using Schemata.Authorization.Scim.Features;
using Schemata.Authorization.Skeleton.Entities;
using Schemata.Scim;

namespace Microsoft.AspNetCore.Builder;

/// <summary>Configures SCIM provisioning for the host-selected Application entity type.</summary>
public static class SchemataAuthorizationBuilderExtensions
{
    public static SchemataAuthorizationBuilder<TApp, TAuth, TScope, TSubjectMapping> UseScim<TApp, TAuth, TScope, TSubjectMapping>(
        this SchemataAuthorizationBuilder<TApp, TAuth, TScope, TSubjectMapping> builder,
        Action<SchemataScimBuilder>? configure = null
    )
        where TApp : SchemataApplication, new()
        where TAuth : SchemataAuthorization, new()
        where TScope : SchemataScope
        where TSubjectMapping : SchemataSubjectMapping, new() {
        builder.AddFeature<SchemataAuthorizationScimFeature<TApp>>();
        configure?.Invoke(new(builder.Schemata, builder.Services));
        return builder;
    }
}

