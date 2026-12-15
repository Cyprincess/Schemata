using System;
using System.Collections.Generic;
using Microsoft.AspNetCore.Mvc.ApplicationModels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Schemata.Authorization.Foundation.Authentication;
using Schemata.Authorization.Skeleton;

namespace Schemata.Authorization.Foundation.Controllers;

/// <summary>
///     Removes <see cref="ConnectController" /> actions whose backing capability is not enabled.
///     Route absence — not a runtime dispatch failure — is the contract for an inactive capability.
/// </summary>
public sealed class ConnectControllerConvention : IControllerModelConvention
{
    private static readonly IReadOnlyDictionary<string, string> Capabilities = new Dictionary<string, string> {
        [nameof(ConnectController.AuthorizeGet)]       = AuthorizationCapabilities.Authorize,
        [nameof(ConnectController.AuthorizePost)]      = AuthorizationCapabilities.Authorize,
        [nameof(ConnectController.CheckSession)]       = AuthorizationCapabilities.CheckSession,
        [nameof(ConnectController.Device)]             = AuthorizationCapabilities.Device,
        [nameof(ConnectController.EndSessionGet)]      = AuthorizationCapabilities.EndSession,
        [nameof(ConnectController.EndSessionPost)]     = AuthorizationCapabilities.EndSession,
        [nameof(ConnectController.Interact)]           = AuthorizationCapabilities.Interact,
        [nameof(ConnectController.ApproveInteraction)] = AuthorizationCapabilities.Interact,
        [nameof(ConnectController.DenyInteraction)]    = AuthorizationCapabilities.Interact,
        [nameof(ConnectController.Introspect)]         = AuthorizationCapabilities.Introspect,
        [nameof(ConnectController.Par)]                = AuthorizationCapabilities.Par,
        [nameof(ConnectController.Profile)]            = AuthorizationCapabilities.Profile,
        [nameof(ConnectController.Revoke)]             = AuthorizationCapabilities.Revoke,
        [nameof(ConnectController.Token)]              = AuthorizationCapabilities.Token,
        [nameof(ConnectController.Register)]           = AuthorizationCapabilities.Register,
        [nameof(ConnectController.RegisterRead)]       = AuthorizationCapabilities.Register,
        [nameof(ConnectController.RegisterReplace)]    = AuthorizationCapabilities.RegisterReplace,
        [nameof(ConnectController.RegisterDelete)]     = AuthorizationCapabilities.RegisterDelete,
    };

    private readonly IServiceProvider _services;

    public ConnectControllerConvention(IServiceProvider services) { _services = services; }

    #region IControllerModelConvention Members

    public void Apply(ControllerModel controller) {
        if (controller.ControllerType != typeof(ConnectController)) {
            return;
        }

        var capabilities = _services.GetRequiredService<AuthorizationCapabilityRegistry>();

        var issuer = CanonicalIssuer.Validate(_services.GetRequiredService<IOptions<SchemataAuthorizationOptions>>().Value.Issuer);
        foreach (var selector in controller.Selectors) {
            if (selector.AttributeRouteModel is { } route) {
                route.Template = "~" + CanonicalIssuer.Path(issuer) + "/Connect";
            }
        }

        for (var i = controller.Actions.Count - 1; i >= 0; i--) {
            if (!Capabilities.TryGetValue(controller.Actions[i].ActionName, out var capability)
             || !capabilities.Has(capability)) {
                controller.Actions.RemoveAt(i);
            }
        }
    }

    #endregion
}
