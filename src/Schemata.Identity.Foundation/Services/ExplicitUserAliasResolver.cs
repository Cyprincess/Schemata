using Schemata.Identity.Skeleton.Models;
using Schemata.Identity.Skeleton.Services;

namespace Schemata.Identity.Foundation.Services;

/// <summary>Selects the registration or login key declared by <c>username_type</c>.</summary>
public sealed class ExplicitUserAliasResolver : IUserAliasResolver
{
    public UserAliasSelection ResolveRegistration(RegisterRequest request) {
        var phone = UserAliasSelectionRules.AssemblePhone(request.PhoneNumber, request.PhoneRegion);
        request.PhoneNumber = phone;
        return Select(request.Username, request.EmailAddress, phone, request.UsernameType);
    }

    public UserAliasSelection ResolveLogin(LoginRequest request) {
        var phone = UserAliasSelectionRules.AssemblePhone(request.PhoneNumber, request.PhoneRegion);
        return Select(request.Username, request.EmailAddress, phone, request.UsernameType);
    }

    private static UserAliasSelection Select(string? username, string? email, string? phone, string? type) {
        var selectedType = UserAliasSelectionRules.Required(type, "username_type");
        return selectedType switch {
            "user-name"    => Selection(UserAliasType.UserName, UserAliasSelectionRules.Required(username, "username")),
            "email"        => Selection(UserAliasType.Email, UserAliasSelectionRules.Required(email, "email_address")),
            "phone-number" => Selection(UserAliasType.PhoneNumber, UserAliasSelectionRules.Required(phone, "phone_number")),
            var _ => throw UserAliasSelectionRules.Invalid(
                "username_type", "The username_type must be user-name, email, or phone-number."),
        };
    }

    private static UserAliasSelection Selection(UserAliasType type, string value) => new(type, value, value);
}
