using System.Collections.Generic;
using Microsoft.AspNetCore.Identity;
using Schemata.Abstractions;
using Schemata.Abstractions.Errors;
using Schemata.Identity.Skeleton;

namespace Schemata.Identity.Foundation.Services;

/// <summary>
///     Localizes <see cref="IdentityError" /> descriptions through
///     <see cref="IdentityResources" /> and <see cref="SchemataResources" /> so
///     <c>IdentityResult</c> failures surface in the caller's locale; the <c>Code</c>
///     values are unchanged, keeping the UPPER_SNAKE_CASE <c>ErrorFieldViolation.Reason</c>
///     mapping intact.
/// </summary>
public sealed class SchemataErrorDescriber : IdentityErrorDescriber
{
    static SchemataErrorDescriber() {
        LocalizedMessageFormatter.Register(IdentityResources.ResourceManager);
    }

    public override IdentityError DefaultError() {
        return Err(base.DefaultError(), IdentityResources.DEFAULT_ERROR);
    }

    public override IdentityError ConcurrencyFailure() {
        return Err(base.ConcurrencyFailure(), IdentityResources.CONCURRENCY_FAILURE);
    }

    public override IdentityError InvalidUserName(string? userName) {
        return Err(base.InvalidUserName(userName), IdentityResources.INVALID_USER_NAME, new() { ["userName"] = userName });
    }

    public override IdentityError InvalidEmail(string? email) {
        return Err(base.InvalidEmail(email), IdentityResources.INVALID_EMAIL, new() { ["email"] = email });
    }

    public override IdentityError DuplicateUserName(string userName) {
        return Err(base.DuplicateUserName(userName), IdentityResources.DUPLICATE_USER_NAME, new() { ["userName"] = userName });
    }

    public override IdentityError DuplicateEmail(string email) {
        return Err(base.DuplicateEmail(email), IdentityResources.DUPLICATE_EMAIL, new() { ["email"] = email });
    }

    public override IdentityError InvalidRoleName(string? role) {
        return Err(base.InvalidRoleName(role), IdentityResources.INVALID_ROLE_NAME, new() { ["role"] = role });
    }

    public override IdentityError DuplicateRoleName(string role) {
        return Err(base.DuplicateRoleName(role), IdentityResources.DUPLICATE_ROLE_NAME, new() { ["role"] = role });
    }

    public override IdentityError UserAlreadyInRole(string role) {
        return Err(base.UserAlreadyInRole(role), IdentityResources.USER_ALREADY_IN_ROLE, new() { ["role"] = role });
    }

    public override IdentityError UserNotInRole(string role) {
        return Err(base.UserNotInRole(role), IdentityResources.USER_NOT_IN_ROLE, new() { ["role"] = role });
    }

    public override IdentityError PasswordTooShort(int length) {
        return Err(base.PasswordTooShort(length), IdentityResources.PASSWORD_TOO_SHORT, new() { ["length"] = length.ToString() });
    }

    public override IdentityError PasswordRequiresUniqueChars(int uniqueChars) {
        return Err(base.PasswordRequiresUniqueChars(uniqueChars), IdentityResources.PASSWORD_REQUIRES_UNIQUE_CHARS, new() {
            ["uniqueChars"] = uniqueChars.ToString(),
        });
    }

    public override IdentityError PasswordRequiresNonAlphanumeric() {
        return Err(base.PasswordRequiresNonAlphanumeric(), IdentityResources.PASSWORD_REQUIRES_NON_ALPHANUMERIC);
    }

    public override IdentityError PasswordRequiresDigit() {
        return Err(base.PasswordRequiresDigit(), IdentityResources.PASSWORD_REQUIRES_DIGIT);
    }

    public override IdentityError PasswordRequiresLower() {
        return Err(base.PasswordRequiresLower(), IdentityResources.PASSWORD_REQUIRES_LOWER);
    }

    public override IdentityError PasswordRequiresUpper() {
        return Err(base.PasswordRequiresUpper(), IdentityResources.PASSWORD_REQUIRES_UPPER);
    }

    public override IdentityError InvalidToken() {
        return Err(base.InvalidToken(), SchemataResources.INVALID_TOKEN);
    }

    public override IdentityError RecoveryCodeRedemptionFailed() {
        return Err(base.RecoveryCodeRedemptionFailed(), IdentityResources.RECOVERY_CODE_REDEMPTION_FAILED);
    }

    public override IdentityError LoginAlreadyAssociated() {
        return Err(base.LoginAlreadyAssociated(), IdentityResources.LOGIN_ALREADY_ASSOCIATED);
    }

    public override IdentityError UserAlreadyHasPassword() {
        return Err(base.UserAlreadyHasPassword(), IdentityResources.USER_ALREADY_HAS_PASSWORD);
    }

    public override IdentityError PasswordMismatch() {
        return Err(base.PasswordMismatch(), IdentityResources.PASSWORD_MISMATCH);
    }

    private static IdentityError Err(IdentityError error, string key, Dictionary<string, string?>? args = null) {
        error.Description = LocalizedMessageFormatter.FormatLocalized(key, args) ?? key;

        return error;
    }
}
