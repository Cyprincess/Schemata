#nullable enable

using System;
using Microsoft.AspNetCore.Cors;
using Microsoft.AspNetCore.Mvc.ApplicationModels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Schemata.Abstractions;
using Schemata.Authorization.Foundation.Authentication;
using Schemata.Authorization.Foundation.Commands;
using Schemata.Authorization.Foundation.Queries;
using Schemata.Authorization.Skeleton;
using Schemata.Authorization.Skeleton.Models;
using Schemata.Core;
using Schemata.Core.Features;
using Schemata.Dispatch;

namespace Schemata.Authorization.Foundation.Controllers;

/// <summary>Maps Connect actions backed by installed request handlers at the configured issuer path.</summary>
public sealed class ConnectControllerConvention(IServiceProvider services) : IControllerModelConvention
{
    internal static bool HasAction(IServiceProviderIsService installed, string action) {
        return action switch {
            nameof(ConnectController.AuthorizeGet) or nameof(ConnectController.AuthorizePost) =>
                installed.IsService(typeof(IRequestHandler<AuthorizeEndpointRequest, AuthorizationResult>)),
            nameof(ConnectController.CheckSession) => installed.IsService(typeof(IRequestHandler<CheckSessionEndpointRequest, string>)),
            nameof(ConnectController.Device) => installed.IsService(typeof(IRequestHandler<DeviceAuthorizeEndpointRequest, AuthorizationResult>)),
            nameof(ConnectController.EndSessionGet) or nameof(ConnectController.EndSessionPost) =>
                installed.IsService(typeof(IRequestHandler<EndSessionEndpointRequest, AuthorizationResult>)),
            nameof(ConnectController.Interact) => installed.IsService(typeof(IRequestHandler<InteractionDetailsQuery, AuthorizationResult>)),
            nameof(ConnectController.ApproveInteraction) => installed.IsService(typeof(IRequestHandler<InteractionApproveRequest, AuthorizationResult>)),
            nameof(ConnectController.DenyInteraction) => installed.IsService(typeof(IRequestHandler<InteractionDenyRequest, Unit>)),
            nameof(ConnectController.Introspect) => installed.IsService(typeof(IRequestHandler<IntrospectionEndpointQuery, IntrospectionResponse>)),
            nameof(ConnectController.Par) => installed.IsService(typeof(IRequestHandler<ParEndpointRequest, AuthorizationResult>)),
            nameof(ConnectController.Profile) => installed.IsService(typeof(IRequestHandler<UserInfoEndpointQuery, AuthorizationResult>)),
            nameof(ConnectController.Revoke) => installed.IsService(typeof(IRequestHandler<RevokeEndpointRequest, Unit>)),
            nameof(ConnectController.Token) => installed.IsService(typeof(IRequestHandler<TokenEndpointRequest, AuthorizationResult>)),
            nameof(ConnectController.Register) => installed.IsService(typeof(IRequestHandler<RegisterEndpointQuery, RegistrationResponse>)),
            nameof(ConnectController.RegisterRead) => installed.IsService(typeof(IRequestHandler<RegisterReadQuery, RegistrationResponse?>)),
            nameof(ConnectController.RegisterReplace) => installed.IsService(typeof(IRequestHandler<RegisterReplaceQuery, RegistrationResponse?>)),
            nameof(ConnectController.RegisterDelete) => installed.IsService(typeof(IRequestHandler<RegisterDeleteQuery, bool>)),
            _ => false,
        };
    }

    public void Apply(ControllerModel controller) {
        if (controller.ControllerType != typeof(ConnectController)) {
            return;
        }

        var installed = services.GetRequiredService<IServiceProviderIsService>();
        var cors      = services.GetRequiredService<SchemataOptions>().HasFeature<SchemataCorsFeature>();
        var issuer    = CanonicalIssuer.Validate(services.GetRequiredService<IOptions<SchemataAuthorizationOptions>>().Value.Issuer);
        foreach (var selector in controller.Selectors) {
            if (selector.AttributeRouteModel is { } route) {
                route.Template = "~" + CanonicalIssuer.Path(issuer) + "/Connect";
            }
        }

        for (var i = controller.Actions.Count - 1; i >= 0; i--) {
            var action = controller.Actions[i];
            if (!HasAction(installed, action.ActionName)) {
                controller.Actions.RemoveAt(i);
                continue;
            }

            if (cors && action.ActionName is nameof(ConnectController.AuthorizeGet) or nameof(ConnectController.AuthorizePost)) {
                foreach (var selector in action.Selectors) {
                    selector.EndpointMetadata.Add(new DisableCorsAttribute());
                }
            }
        }
    }
}
