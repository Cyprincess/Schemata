using Microsoft.AspNetCore.Mvc.ApplicationModels;
using Schemata.Identity.Foundation.Controllers;
using Schemata.Identity.Skeleton;
using Schemata.Identity.Skeleton.Entities;

namespace Schemata.Identity.Foundation.Runtime;

internal sealed class IdentityControllerConvention<TUser>(IdentityCapabilityRegistry capabilities) : IControllerModelConvention
    where TUser : SchemataUser, new()
{
    public void Apply(ControllerModel controller) {
        if (controller.ControllerType != typeof(AuthenticateController<TUser>)) return;
        for (var i = controller.Actions.Count - 1; i >= 0; i--) {
            var capability = controller.Actions[i].ActionName switch {
                "Register"      => IdentityCapabilities.Register,
                "Confirm"       => IdentityCapabilities.Confirm,
                "Code"          => IdentityCapabilities.Code,
                "Forgot"        => IdentityCapabilities.Forgot,
                "Reset"         => IdentityCapabilities.Reset,
                "Email"         => IdentityCapabilities.Email,
                "Phone"         => IdentityCapabilities.Phone,
                "Password"      => IdentityCapabilities.Password,
                "Authenticator" => IdentityCapabilities.Authenticator,
                "Enroll"        => IdentityCapabilities.Enroll,
                "Downgrade"     => IdentityCapabilities.Downgrade,
                _               => null,
            };
            if (capability is not null && !capabilities.Has(capability)) controller.Actions.RemoveAt(i);
        }
    }
}
