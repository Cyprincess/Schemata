using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;

namespace Schemata.Identity.Skeleton.Services;

/// <summary>Validates identity usernames via <see cref="UserManager{TUser}.NormalizeName" /> and enforces uniqueness in a single pass.</summary>
/// <typeparam name="TUser">The user entity type.</typeparam>
public sealed class PrecisUserValidator<TUser>(IdentityErrorDescriber? errors = null) : UserValidator<TUser>(errors)
    where TUser : class
{
    public override async Task<IdentityResult> ValidateAsync(UserManager<TUser> manager, TUser user) {
        ArgumentNullException.ThrowIfNull(manager);
        ArgumentNullException.ThrowIfNull(user);

        var violations = new List<IdentityError>();
        await ValidateUserNameAsync(manager, user, violations);
        if (manager.Options.User.RequireUniqueEmail) {
            await ValidateEmailAsync(manager, user, violations);
        }

        return violations.Count == 0 ? IdentityResult.Success : IdentityResult.Failed([.. violations]);
    }

    private async Task ValidateUserNameAsync(UserManager<TUser> manager, TUser user, List<IdentityError> violations) {
        var userName = await manager.GetUserNameAsync(user);
        if (string.IsNullOrWhiteSpace(userName)) {
            violations.Add(Describer.InvalidUserName(userName));
            return;
        }

        try {
            manager.NormalizeName(userName);
        } catch (FormatException) {
            violations.Add(Describer.InvalidUserName(userName));
            return;
        }

        var existing = await manager.FindByNameAsync(userName);
        if (existing is not null
         && !string.Equals(await manager.GetUserIdAsync(existing), await manager.GetUserIdAsync(user), StringComparison.Ordinal)) {
            violations.Add(Describer.DuplicateUserName(userName));
        }
    }

    private async Task ValidateEmailAsync(UserManager<TUser> manager, TUser user, List<IdentityError> violations) {
        var email = await manager.GetEmailAsync(user);
        if (string.IsNullOrWhiteSpace(email) || !new EmailAddressAttribute().IsValid(email)) {
            violations.Add(Describer.InvalidEmail(email));
            return;
        }

        var existing = await manager.FindByEmailAsync(email);
        if (existing is not null
         && !string.Equals(await manager.GetUserIdAsync(existing), await manager.GetUserIdAsync(user), StringComparison.Ordinal)) {
            violations.Add(Describer.DuplicateEmail(email));
        }
    }
}
