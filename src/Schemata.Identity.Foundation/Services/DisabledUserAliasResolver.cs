using Schemata.Abstractions.Errors;
using Schemata.Abstractions.Exceptions;
using Schemata.Identity.Skeleton.Models;
using Schemata.Identity.Skeleton.Services;

namespace Schemata.Identity.Foundation.Services;

/// <summary>Accepts only explicit usernames during registration and login while preserving registration contacts.</summary>
public sealed class DisabledUserAliasResolver : IUserAliasResolver
{
    public UserAliasSelection ResolveRegistration(RegisterRequest request) {
        request.PhoneNumber = UserAliasSelectionRules.AssemblePhone(request.PhoneNumber, request.PhoneRegion);
        if (!string.IsNullOrWhiteSpace(request.UsernameType)) {
            throw UserAliasSelectionRules.Invalid("username_type", "The username_type field requires Explicit alias mode.");
        }

        var name = UserAliasSelectionRules.Required(request.Username, "username");
        return new(UserAliasType.UserName, name, name);
    }

    public UserAliasSelection ResolveLogin(LoginRequest request) {
        var phone = UserAliasSelectionRules.AssemblePhone(request.PhoneNumber, request.PhoneRegion);
        if (!string.IsNullOrWhiteSpace(request.UsernameType)) {
            throw UserAliasSelectionRules.Invalid("username_type", "The username_type field requires Explicit alias mode.");
        }

        var name = UserAliasSelectionRules.Required(request.Username, "username");
        if (!string.IsNullOrWhiteSpace(request.EmailAddress) || !string.IsNullOrWhiteSpace(phone)) {
            throw UserAliasSelectionRules.Invalid("username", "Disabled alias mode accepts only the username login key.");
        }

        return new(UserAliasType.UserName, name, name);
    }
}

internal static class UserAliasSelectionRules
{
    internal static string CanonicalPhone(IPhoneNumberNormalizer phoneNumbers, string? phone) {
        if (phone is null) {
            throw Invalid("phone_number", "The phone_number field is required by the selected alias mode.");
        }

        try {
            return phoneNumbers.NormalizePhoneNumber(phone);
        } catch (System.FormatException) {
            throw Invalid("phone_number", "The phone number must be a complete E.164 value with at most 15 digits.");
        }
    }

    internal static string Required(string? value, string field) {
        if (string.IsNullOrWhiteSpace(value)) {
            throw Invalid(field, $"The {field} field is required by the selected alias mode.");
        }

        return value;
    }

    internal static string? AssemblePhone(string? phone, string? region) {
        if (string.IsNullOrWhiteSpace(region)) {
            return phone;
        }

        if (string.IsNullOrWhiteSpace(phone)) {
            throw Invalid("phone_number", "A split phone requires its national number.");
        }

        if (phone.StartsWith('+')) {
            throw Invalid("phone_number", "A complete phone and the split phone form are ambiguous.");
        }

        var prefix = region.StartsWith('+') ? region : $"+{region}";
        return prefix + phone;
    }

    internal static ValidationException Invalid(string field, string description) {
        return new([new ErrorFieldViolation { Field = field, Reason = "INVALID_ALIAS", Description = description }]);
    }
}
