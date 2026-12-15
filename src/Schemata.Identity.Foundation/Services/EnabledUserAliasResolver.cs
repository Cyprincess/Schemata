using Schemata.Identity.Skeleton.Models;
using Schemata.Identity.Skeleton.Services;

namespace Schemata.Identity.Foundation.Services;

/// <summary>Prefers username, falling back to an unambiguous email or phone alias.</summary>
public sealed class EnabledUserAliasResolver(IPhoneNumberNormalizer phoneNumbers) : IUserAliasResolver
{
    public UserAliasSelection ResolveRegistration(RegisterRequest request) {
        var phone = UserAliasSelectionRules.AssemblePhone(request.PhoneNumber, request.PhoneRegion);
        request.PhoneNumber = phone;
        var selected = Select(request.Username, request.EmailAddress, phone, request.UsernameType);
        return selected.Type == UserAliasType.PhoneNumber
            ? selected with { RegistrationName = UserAliasSelectionRules.CanonicalPhone(phoneNumbers, phone) }
            : selected;
    }

    public UserAliasSelection ResolveLogin(LoginRequest request) {
        var phone = UserAliasSelectionRules.AssemblePhone(request.PhoneNumber, request.PhoneRegion);
        return Select(request.Username, request.EmailAddress, phone, request.UsernameType);
    }

    private static UserAliasSelection Select(string? username, string? email, string? phone, string? type) {
        if (!string.IsNullOrWhiteSpace(type)) {
            throw UserAliasSelectionRules.Invalid("username_type", "The username_type field requires Explicit alias mode.");
        }

        if (!string.IsNullOrWhiteSpace(username)) {
            return new(UserAliasType.UserName, username, username);
        }

        var hasEmail = !string.IsNullOrWhiteSpace(email);
        var hasPhone = !string.IsNullOrWhiteSpace(phone);
        if (hasEmail == hasPhone) {
            throw UserAliasSelectionRules.Invalid("username", hasEmail
                ? "Email and phone aliases are ambiguous without an explicit username_type."
                : "Supply a username, email address, or phone number.");
        }

        if (hasEmail) {
            var value = UserAliasSelectionRules.Required(email, "email_address");
            return new(UserAliasType.Email, value, value);
        }

        var number = UserAliasSelectionRules.Required(phone, "phone_number");
        return new(UserAliasType.PhoneNumber, number, number);
    }
}
