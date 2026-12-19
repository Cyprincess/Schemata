using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Exceptions;
using Schemata.Entity.Repository;
using Schemata.Identity.Skeleton.Entities;
using Schemata.Identity.Skeleton;

namespace Schemata.Identity.Skeleton.Stores;

/// <summary>
///     Repository-backed user store that routes identity queries through the
///     <see cref="IRepository{TEntity}" /> advisor pipeline.
/// </summary>
/// <typeparam name="TUser">The user entity type.</typeparam>
/// <typeparam name="TRole">The role entity type.</typeparam>
/// <typeparam name="TUserClaim">The user claim entity type.</typeparam>
/// <typeparam name="TUserRole">The user-role link entity type.</typeparam>
/// <typeparam name="TUserLogin">The user login entity type.</typeparam>
/// <typeparam name="TUserToken">The user token entity type.</typeparam>
/// <typeparam name="TRoleClaim">The role claim entity type.</typeparam>
public class SchemataUserStore<TUser, TRole, TUserClaim, TUserRole, TUserLogin, TUserToken, TRoleClaim> :
    IUserLoginStore<TUser>, IUserClaimStore<TUser>, IUserPasswordStore<TUser>, IUserSecurityStampStore<TUser>,
    IUserEmailStore<TUser>, IUserLockoutStore<TUser>, IUserTwoFactorStore<TUser>, IUserAuthenticationTokenStore<TUser>,
    IUserAuthenticatorKeyStore<TUser>, IUserTwoFactorRecoveryCodeStore<TUser>, IUserRoleStore<TUser>,
    IUserCanonicalNameStore<TUser>, IUserDisplayNameStore<TUser>, IUserPhoneStore<TUser>,
    IUserPrincipalNameStore<TUser>, IProtectedUserStore<TUser>, IUserProvisioningStore<TUser>
    where TUser : SchemataUser
    where TRole : SchemataRole
    where TUserClaim : SchemataUserClaim, new()
    where TUserRole : SchemataUserRole, new()
    where TUserLogin : SchemataUserLogin, new()
    where TUserToken : SchemataUserToken, new()
    where TRoleClaim : SchemataRoleClaim, new()
{
    static SchemataUserStore() {
        IdentitySkeletonLocalization.EnsureRegistered();
    }

    private const string InternalLoginProvider     = "[AspNetUserStore]";
    private const string AuthenticatorKeyTokenName = "AuthenticatorKey";
    private const string RecoveryCodeTokenName     = "RecoveryCodes";

    /// <summary>Repository for user claims.</summary>
    protected readonly IRepository<TUserClaim> UserClaimsRepository;

    /// <summary>Repository for user logins.</summary>
    protected readonly IRepository<TUserLogin> UserLoginsRepository;

    /// <summary>Repository for user-role links.</summary>
    protected readonly IRepository<TUserRole> UserRoleRepository;

    /// <summary>Repository for user tokens.</summary>
    protected readonly IRepository<TUserToken> UserTokensRepository;

    private bool _disposed;

    /// <summary>
    ///     Initializes a user store with repositories for users, roles, and user relation entities,
    ///     plus the user resource mutation owner that performs row writes.
    /// </summary>
    public SchemataUserStore(
        IRepository<TUserClaim>  userClaims,
        IRepository<TUserRole>   userRole,
        IRepository<TUserLogin>  userLogins,
        IRepository<TUserToken>  userTokens,
        IResourceMutation<TUser> mutation,
        IServiceProvider        services,
        IdentityErrorDescriber?  describer = null
    ) {
        UserClaimsRepository = userClaims;
        UserLoginsRepository = userLogins;
        UserRoleRepository   = userRole;
        UserTokensRepository = userTokens;
        _mutation            = mutation;
        _services            = services;
        ErrorDescriber       = describer ?? new IdentityErrorDescriber();
    }

    private readonly IResourceMutation<TUser> _mutation;
    private readonly IServiceProvider _services;

    /// <summary>Provides localized error messages for identity operations.</summary>
    public IdentityErrorDescriber ErrorDescriber { get; set; }

    #region IUserAuthenticationTokenStore<TUser> Members

    public virtual async Task SetTokenAsync(
        TUser             user,
        string            loginProvider,
        string            name,
        string?           value,
        CancellationToken ct = default
    ) {
        ct.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        if (user is null) {
            throw new ArgumentNullException(nameof(user));
        }

        var token = await FindTokenAsync(user, loginProvider, name, ct);
        if (token is null) {
            await UserTokensRepository.AddAsync(CreateUserToken(user, loginProvider, name, value), ct);
        } else {
            token.Value = value;
            await UserTokensRepository.UpdateAsync(token, ct);
        }
        await UserTokensRepository.CommitAsync(ct);
    }

    public virtual async Task RemoveTokenAsync(
        TUser             user,
        string            loginProvider,
        string            name,
        CancellationToken ct = default
    ) {
        ct.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        if (user is null) {
            throw new ArgumentNullException(nameof(user));
        }

        var entry = await FindTokenAsync(user, loginProvider, name, ct);
        if (entry is null) {
            return;
        }

        await UserTokensRepository.RemoveAsync(entry, ct);
        await UserTokensRepository.CommitAsync(ct);
    }

    public virtual async Task<string?> GetTokenAsync(
        TUser             user,
        string            loginProvider,
        string            name,
        CancellationToken ct = default
    ) {
        ct.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        if (user is null) {
            throw new ArgumentNullException(nameof(user));
        }

        var entry = await FindTokenAsync(user, loginProvider, name, ct);
        return entry?.Value;
    }

    #endregion

    #region IUserAuthenticatorKeyStore<TUser> Members

    public virtual Task SetAuthenticatorKeyAsync(TUser user, string key, CancellationToken ct = default) {
        return SetTokenAsync(user, InternalLoginProvider, AuthenticatorKeyTokenName, key, ct);
    }

    public virtual Task<string?> GetAuthenticatorKeyAsync(TUser user, CancellationToken ct = default) {
        return GetTokenAsync(user, InternalLoginProvider, AuthenticatorKeyTokenName, ct);
    }

    #endregion

    #region IUserCanonicalNameStore<TUser> Members

    public virtual async Task<TUser?> FindByCanonicalNameAsync(string canonicalName, CancellationToken ct) {
        ct.ThrowIfCancellationRequested();
        ThrowIfDisposed();

        await using var users = _services.GetRequiredService<IRepository<TUser>>();
        return await users.SingleOrDefaultAsync(q => q.Where(u => u.CanonicalName == canonicalName), ct);
    }

    #endregion

    #region IUserClaimStore<TUser> Members

    public virtual async Task<IList<Claim>> GetClaimsAsync(TUser user, CancellationToken ct = default) {
        ThrowIfDisposed();
        if (user is null) {
            throw new ArgumentNullException(nameof(user));
        }

        return await UserClaimsRepository.ListAsync(q => q.Where(uc => uc.UserId == user.CanonicalName), ct)
                                         .Map(c => c.ToClaim(), ct)
                                         .ToListAsync(ct);
    }

    public virtual async Task AddClaimsAsync(TUser user, IEnumerable<Claim> claims, CancellationToken ct = default) {
        ThrowIfDisposed();
        if (user is null) {
            throw new ArgumentNullException(nameof(user));
        }

        if (claims is null) {
            throw new ArgumentNullException(nameof(claims));
        }

        foreach (var claim in claims) {
            await UserClaimsRepository.AddAsync(CreateUserClaim(user, claim), ct);
        }

        await UserClaimsRepository.CommitAsync(ct);
    }

    public virtual async Task ReplaceClaimAsync(
        TUser             user,
        Claim             claim,
        Claim             newClaim,
        CancellationToken ct = default
    ) {
        ThrowIfDisposed();
        if (user is null) {
            throw new ArgumentNullException(nameof(user));
        }

        if (claim is null) {
            throw new ArgumentNullException(nameof(claim));
        }

        if (newClaim is null) {
            throw new ArgumentNullException(nameof(newClaim));
        }

        var claims = await UserClaimsRepository
                          .ListAsync(
                               q => q.Where(uc => uc.UserId == user.CanonicalName
                                               && uc.ClaimValue == claim.Value
                                               && uc.ClaimType == claim.Type), ct)
                          .ToListAsync(ct);
        foreach (var matched in claims) {
            matched.ClaimValue = newClaim.Value;
            matched.ClaimType  = newClaim.Type;
            await UserClaimsRepository.UpdateAsync(matched, ct);
        }

        await UserClaimsRepository.CommitAsync(ct);
    }

    public virtual async Task RemoveClaimsAsync(TUser user, IEnumerable<Claim> claims, CancellationToken ct = default) {
        ThrowIfDisposed();
        if (user is null) {
            throw new ArgumentNullException(nameof(user));
        }

        if (claims is null) {
            throw new ArgumentNullException(nameof(claims));
        }

        await using var repository = _services.GetRequiredService<IRepository<TUserClaim>>();
        await using var unit = repository.Begin();
        foreach (var claim in claims) {
            Guid? cursor = null;
            while (true) {
                ct.ThrowIfCancellationRequested();
                var page = await repository.ListAsync(q => {
                    var query = q.Where(uc => uc.UserId == user.CanonicalName
                                           && uc.ClaimValue == claim.Value
                                           && uc.ClaimType == claim.Type);
                    if (cursor is not null) {
                        query = query.Where(uc => uc.Uid.CompareTo(cursor.Value) > 0);
                    }

                    return query.OrderBy(uc => uc.Uid).Take(100);
                }, ct).ToListAsync(ct);
                if (page.Count == 0) break;

                cursor = page[^1].Uid;
                foreach (var row in page) {
                    ct.ThrowIfCancellationRequested();
                    await repository.RemoveAsync(row, ct);
                }
            }
        }

        await unit.CommitAsync(ct);
    }

    public virtual async Task<IList<TUser>> GetUsersForClaimAsync(Claim claim, CancellationToken ct = default) {
        ct.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        if (claim is null) {
            throw new ArgumentNullException(nameof(claim));
        }

        var users = await UserClaimsRepository
                         .ListAsync(
                              q => q.Where(uc => uc.ClaimValue == claim.Value && uc.ClaimType == claim.Type)
                                    .Select(uc => uc.UserId), ct)
                         .ToListAsync(ct);

        await using var repository = _services.GetRequiredService<IRepository<TUser>>();
        return await repository.ListAsync(q => q.Where(u => users.Contains(u.CanonicalName!)), ct).ToListAsync(ct);
    }

    #endregion

    #region IUserDisplayNameStore<TUser> Members

    public virtual Task<string?> GetDisplayNameAsync(TUser user, CancellationToken ct) {
        ct.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        if (user is null) {
            throw new ArgumentNullException(nameof(user));
        }

        return Task.FromResult(user.DisplayName);
    }

    #endregion

    #region IUserEmailStore<TUser> Members

    public virtual Task SetEmailAsync(TUser user, string? email, CancellationToken ct = default) {
        ct.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        if (user is null) {
            throw new ArgumentNullException(nameof(user));
        }

        user.Email = email;

        return Task.CompletedTask;
    }

    public virtual Task<string?> GetEmailAsync(TUser user, CancellationToken ct = default) {
        ct.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        if (user is null) {
            throw new ArgumentNullException(nameof(user));
        }

        return Task.FromResult(user.Email);
    }

    public virtual Task<bool> GetEmailConfirmedAsync(TUser user, CancellationToken ct = default) {
        ct.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        if (user is null) {
            throw new ArgumentNullException(nameof(user));
        }

        return Task.FromResult(user.EmailConfirmed);
    }

    public virtual Task SetEmailConfirmedAsync(TUser user, bool confirmed, CancellationToken ct = default) {
        ct.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        if (user is null) {
            throw new ArgumentNullException(nameof(user));
        }

        user.EmailConfirmed = confirmed;

        return Task.CompletedTask;
    }

    public virtual async Task<TUser?> FindByEmailAsync(string normalizedEmail, CancellationToken ct = default) {
        ct.ThrowIfCancellationRequested();
        ThrowIfDisposed();

        await using var users = _services.GetRequiredService<IRepository<TUser>>();
        return await FindUniqueAsync(users, query => query.Where(u => u.NormalizedEmail == normalizedEmail), ct);
    }

    public virtual Task<string?> GetNormalizedEmailAsync(TUser user, CancellationToken ct = default) {
        ct.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        if (user is null) {
            throw new ArgumentNullException(nameof(user));
        }

        return Task.FromResult(user.NormalizedEmail);
    }

    public virtual Task SetNormalizedEmailAsync(TUser user, string? normalizedEmail, CancellationToken ct = default) {
        ct.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        if (user is null) {
            throw new ArgumentNullException(nameof(user));
        }

        user.NormalizedEmail = normalizedEmail;

        return Task.CompletedTask;
    }

    #endregion

    #region IUserLockoutStore<TUser> Members

    public virtual Task<DateTimeOffset?> GetLockoutEndDateAsync(TUser user, CancellationToken ct = default) {
        ct.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        if (user is null) {
            throw new ArgumentNullException(nameof(user));
        }

        return Task.FromResult(user.LockoutEnd);
    }

    public virtual Task SetLockoutEndDateAsync(TUser user, DateTimeOffset? lockoutEnd, CancellationToken ct = default) {
        ct.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        if (user is null) {
            throw new ArgumentNullException(nameof(user));
        }

        user.LockoutEnd = lockoutEnd;

        return Task.CompletedTask;
    }

    public virtual Task<int> IncrementAccessFailedCountAsync(TUser user, CancellationToken ct = default) {
        ct.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        if (user is null) {
            throw new ArgumentNullException(nameof(user));
        }

        user.AccessFailedCount++;

        return Task.FromResult(user.AccessFailedCount);
    }

    public virtual Task ResetAccessFailedCountAsync(TUser user, CancellationToken ct = default) {
        ct.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        if (user is null) {
            throw new ArgumentNullException(nameof(user));
        }

        user.AccessFailedCount = 0;

        return Task.CompletedTask;
    }

    public virtual Task<int> GetAccessFailedCountAsync(TUser user, CancellationToken ct = default) {
        ct.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        if (user is null) {
            throw new ArgumentNullException(nameof(user));
        }

        return Task.FromResult(user.AccessFailedCount);
    }

    public virtual Task<bool> GetLockoutEnabledAsync(TUser user, CancellationToken ct = default) {
        ct.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        if (user is null) {
            throw new ArgumentNullException(nameof(user));
        }

        return Task.FromResult(user.LockoutEnabled);
    }

    public virtual Task SetLockoutEnabledAsync(TUser user, bool enabled, CancellationToken ct = default) {
        ct.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        if (user is null) {
            throw new ArgumentNullException(nameof(user));
        }

        user.LockoutEnabled = enabled;

        return Task.CompletedTask;
    }

    #endregion

    #region IUserLoginStore<TUser> Members

    public virtual IUnitOfWork BeginProvisioning() {
        ThrowIfDisposed();
        var users = _services.GetRequiredService<IRepository<TUser>>();
        return users.Begin(IsolationLevel.Serializable);
    }

    public virtual async Task<IdentityResult> CreateAsync(TUser user, CancellationToken ct = default) {
        ct.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(user);
        await using var transaction = BeginProvisioning();
        var result = await CreateAsync(user, transaction, ct);
        if (result.Succeeded) {
            await transaction.CommitAsync(ct);
        }

        return result;
    }

    public virtual async Task<IdentityResult> CreateAsync(
        TUser user,
        IUnitOfWork transaction,
        CancellationToken ct
    ) {
        ct.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(user);
        ArgumentNullException.ThrowIfNull(transaction);
        return await _mutation.CreateAsync(user, transaction, ct) == MutationResult.Applied
            ? IdentityResult.Success
            : IdentityResult.Failed(ErrorDescriber.DefaultError());
    }

    public virtual async Task<IdentityResult> UpdateAsync(TUser user, CancellationToken ct = default) {
        ct.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(user);
        await using var transaction = BeginProvisioning();
        var result = await UpdateAsync(user, transaction, ct);
        if (result.Succeeded) {
            try {
                await transaction.CommitAsync(ct);
            } catch (AbortedException) {
                return IdentityResult.Failed(ErrorDescriber.ConcurrencyFailure());
            }
        }

        return result;
    }

    public virtual async Task<IdentityResult> UpdateAsync(
        TUser user,
        IUnitOfWork transaction,
        CancellationToken ct
    ) {
        ct.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(user);
        ArgumentNullException.ThrowIfNull(transaction);
        try {
            return await _mutation.UpdateAsync(user, transaction, Operations.Update, ct) == MutationResult.Applied
                ? IdentityResult.Success
                : IdentityResult.Failed(ErrorDescriber.DefaultError());
        } catch (AbortedException) {
            return IdentityResult.Failed(ErrorDescriber.ConcurrencyFailure());
        }
    }

    public virtual async Task<IdentityResult> DeleteAsync(TUser user, CancellationToken ct = default) {
        ct.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(user);
        await using var transaction = BeginProvisioning();
        var result = await DeleteAsync(user, transaction, ct);
        if (result.Succeeded) {
            try {
                await transaction.CommitAsync(ct);
            } catch (AbortedException) {
                return IdentityResult.Failed(ErrorDescriber.ConcurrencyFailure());
            }
        }

        return result;
    }

    public virtual async Task<IdentityResult> DeleteAsync(
        TUser user,
        IUnitOfWork transaction,
        CancellationToken ct
    ) {
        ct.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(user);
        ArgumentNullException.ThrowIfNull(transaction);
        try {
            return await _mutation.DeleteAsync(user, transaction, Operations.Delete, ct) == MutationResult.Applied
                ? IdentityResult.Success
                : IdentityResult.Failed(ErrorDescriber.DefaultError());
        } catch (AbortedException) {
            return IdentityResult.Failed(ErrorDescriber.ConcurrencyFailure());
        }
    }

    public virtual Task<string> GetUserIdAsync(TUser user, CancellationToken ct = default) {
        ct.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        if (user is null) {
            throw new ArgumentNullException(nameof(user));
        }

        return Task.FromResult(user.Uid.ToString());
    }

    public virtual Task<string?> GetUserNameAsync(TUser user, CancellationToken ct = default) {
        ct.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        if (user is null) {
            throw new ArgumentNullException(nameof(user));
        }

        return Task.FromResult(user.UserName);
    }

    public virtual Task SetUserNameAsync(TUser user, string? userName, CancellationToken ct = default) {
        ct.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        if (user is null) {
            throw new ArgumentNullException(nameof(user));
        }

        user.UserName = userName;

        return Task.CompletedTask;
    }

    public virtual Task<string?> GetNormalizedUserNameAsync(TUser user, CancellationToken ct = default) {
        ct.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        if (user is null) {
            throw new ArgumentNullException(nameof(user));
        }

        return Task.FromResult(user.NormalizedUserName);
    }

    public virtual Task SetNormalizedUserNameAsync(TUser user, string? normalizedName, CancellationToken ct = default) {
        ct.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        if (user is null) {
            throw new ArgumentNullException(nameof(user));
        }

        user.NormalizedUserName = normalizedName;

        return Task.CompletedTask;
    }

    public virtual async Task<TUser?> FindByIdAsync(string userId, CancellationToken ct = default) {
        ct.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        var id = Guid.Parse(userId);
        await using var users = _services.GetRequiredService<IRepository<TUser>>();
        return await users.SingleOrDefaultAsync(q => q.Where(u => u.Uid == id), ct);
    }

    public virtual async Task<TUser?> FindByNameAsync(string normalizedUserName, CancellationToken ct = default) {
        ct.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        await using var users = _services.GetRequiredService<IRepository<TUser>>();
        return await FindUniqueAsync(users, query => query.Where(u => u.NormalizedUserName == normalizedUserName), ct);
    }

    public virtual void Dispose() { _disposed = true; }

    public virtual async Task AddLoginAsync(TUser user, UserLoginInfo login, CancellationToken ct = default) {
        ct.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        if (user is null) {
            throw new ArgumentNullException(nameof(user));
        }

        if (login is null) {
            throw new ArgumentNullException(nameof(login));
        }

        await UserLoginsRepository.AddAsync(CreateUserLogin(user, login), ct);
        await UserLoginsRepository.CommitAsync(ct);
    }

    public virtual async Task RemoveLoginAsync(
        TUser             user,
        string            loginProvider,
        string            providerKey,
        CancellationToken ct = default
    ) {
        ct.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        if (user is null) {
            throw new ArgumentNullException(nameof(user));
        }

        var entry = await FindUserLoginAsync(user.CanonicalName!, loginProvider, providerKey, ct);
        if (entry is null) {
            return;
        }

        await UserLoginsRepository.RemoveAsync(entry, ct);
        await UserLoginsRepository.CommitAsync(ct);
    }

    public virtual async Task<IList<UserLoginInfo>> GetLoginsAsync(TUser user, CancellationToken ct = default) {
        ct.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        if (user is null) {
            throw new ArgumentNullException(nameof(user));
        }

        return await UserLoginsRepository.ListAsync(q => q.Where(l => l.UserId == user.CanonicalName), ct)
                                         .Map(
                                              l => new UserLoginInfo(l.LoginProvider, l.ProviderKey,
                                                                     l.ProviderDisplayName), ct)
                                         .ToListAsync(ct);
    }

    public virtual async Task<TUser?> FindByLoginAsync(
        string            loginProvider,
        string            providerKey,
        CancellationToken ct = default
    ) {
        ct.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        var userLogin = await FindUserLoginAsync(loginProvider, providerKey, ct);
        if (userLogin is not null) {
            return await FindUserAsync(userLogin.UserId, ct);
        }

        return null;
    }

    #endregion

    #region IUserPasswordStore<TUser> Members

    public virtual Task SetPasswordHashAsync(TUser user, string? passwordHash, CancellationToken ct = default) {
        ct.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        if (user is null) {
            throw new ArgumentNullException(nameof(user));
        }

        user.PasswordHash = passwordHash;

        return Task.CompletedTask;
    }

    public virtual Task<string?> GetPasswordHashAsync(TUser user, CancellationToken ct = default) {
        ct.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        if (user is null) {
            throw new ArgumentNullException(nameof(user));
        }

        return Task.FromResult(user.PasswordHash);
    }

    public virtual Task<bool> HasPasswordAsync(TUser user, CancellationToken ct = default) {
        ct.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        if (user is null) {
            throw new ArgumentNullException(nameof(user));
        }

        return Task.FromResult(user.PasswordHash is not null);
    }

    #endregion

    #region IUserPhoneStore<TUser> Members

    public virtual Task SetPhoneNumberAsync(TUser user, string? phoneNumber, CancellationToken ct = default) {
        ct.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        if (user is null) {
            throw new ArgumentNullException(nameof(user));
        }

        user.PhoneNumber = phoneNumber;

        return Task.CompletedTask;
    }

    public virtual Task<string?> GetPhoneNumberAsync(TUser user, CancellationToken ct = default) {
        ct.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        if (user is null) {
            throw new ArgumentNullException(nameof(user));
        }

        return Task.FromResult(user.PhoneNumber);
    }

    public virtual Task<bool> GetPhoneNumberConfirmedAsync(TUser user, CancellationToken ct = default) {
        ct.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        if (user is null) {
            throw new ArgumentNullException(nameof(user));
        }

        return Task.FromResult(user.PhoneNumberConfirmed);
    }

    public virtual Task SetPhoneNumberConfirmedAsync(TUser user, bool confirmed, CancellationToken ct = default) {
        ct.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        if (user is null) {
            throw new ArgumentNullException(nameof(user));
        }

        user.PhoneNumberConfirmed = confirmed;

        return Task.CompletedTask;
    }

    public virtual async Task<string?> GetPersistedPhoneNumberAsync(Guid uid, IUnitOfWork transaction, CancellationToken ct) {
        await using var users = _services.GetRequiredService<IRepository<TUser>>();
        users.Join(transaction);
        return await users.SingleOrDefaultAsync(query => query.Where(user => user.Uid == uid)
            .Select(user => user.PhoneNumber), ct, new(IgnoreCache: true));
    }

    public virtual async Task<TUser?> FindByPhoneAsync(string phone, CancellationToken ct) {
        ct.ThrowIfCancellationRequested();
        ThrowIfDisposed();

        await using var users = _services.GetRequiredService<IRepository<TUser>>();
        return await FindUniqueAsync(users, query => query.Where(u => u.PhoneNumber == phone), ct);
    }

    private static async Task<TUser?> FindUniqueAsync(
        IRepository<TUser> users,
        Func<IQueryable<TUser>, IQueryable<TUser>> predicate,
        CancellationToken ct
    ) {
        var matches = await users.ListAsync(query => predicate(query).Take(2), ct).ToListAsync(ct);
        return matches.Count == 1 ? matches[0] : null;
    }

    #endregion

    #region IUserPrincipalNameStore<TUser> Members

    public virtual Task<string?> GetUserPrincipalNameAsync(TUser user, CancellationToken ct) {
        return GetNormalizedUserNameAsync(user, ct);
    }

    #endregion

    #region IUserRoleStore<TUser> Members

    public virtual async Task AddToRoleAsync(TUser user, string normalizedRoleName, CancellationToken ct = default) {
        ct.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(user);
        if (string.IsNullOrWhiteSpace(normalizedRoleName)) {
            throw new ArgumentNullException(nameof(normalizedRoleName));
        }

        await using var transaction = BeginProvisioning();
        var role = await FindRoleAsync(normalizedRoleName, ct, transaction) ?? throw RoleNotFound(normalizedRoleName);
        await AddToRoleAsync(user, role, transaction, ct);
        await transaction.CommitAsync(ct);
    }

    public virtual async Task AddToRoleAsync(
        TUser user,
        SchemataRole role,
        IUnitOfWork transaction,
        CancellationToken ct
    ) {
        ct.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(user);
        ArgumentNullException.ThrowIfNull(transaction);
        if (role is not TRole typed) {
            throw new ArgumentException("The role type does not match this user store.", nameof(role));
        }

        var links = _services.GetRequiredService<IRepository<TUserRole>>();
        links.Join(transaction);
        await StageMembershipAddAsync(links, user, typed, ct);
    }

    public virtual async Task RemoveFromRoleAsync(
        TUser             user,
        string            normalizedRoleName,
        CancellationToken ct = default
    ) {
        ct.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(user);
        if (string.IsNullOrWhiteSpace(normalizedRoleName)) {
            throw new ArgumentNullException(nameof(normalizedRoleName));
        }

        await using var transaction = BeginProvisioning();
        var role = await FindRoleAsync(normalizedRoleName, ct, transaction);
        if (role is not null) {
            await RemoveFromRoleAsync(user, role, transaction, ct);
            await transaction.CommitAsync(ct);
        }
    }

    public virtual async Task RemoveFromRoleAsync(
        TUser user,
        SchemataRole role,
        IUnitOfWork transaction,
        CancellationToken ct
    ) {
        ct.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(user);
        ArgumentNullException.ThrowIfNull(transaction);
        if (role is not TRole typed) {
            throw new ArgumentException("The role type does not match this user store.", nameof(role));
        }

        if (user.CanonicalName is not { } userId || typed.CanonicalName is not { } roleId) {
            return;
        }

        var links = _services.GetRequiredService<IRepository<TUserRole>>();
        links.Join(transaction);
        if (await links.FindAsync([userId, roleId], ct, new(IgnoreCache: true)) is { } userRole) {
            await StageMembershipRemoveAsync(links, userRole, ct);
        }
    }

    public virtual async Task<IdentityResult> UpdateRoleMembershipAsync(
        TUser user,
        string normalizedRoleName,
        bool add,
        IUnitOfWork transaction,
        CancellationToken ct
    ) {
        var role = await FindRoleAsync(normalizedRoleName, ct, transaction);
        if (role is null) {
            return add ? throw RoleNotFound(normalizedRoleName)
                       : IdentityResult.Failed(ErrorDescriber.UserNotInRole(normalizedRoleName));
        }

        var links = _services.GetRequiredService<IRepository<TUserRole>>();
        links.Join(transaction);
        var current = user.CanonicalName is { } userId && role.CanonicalName is { } roleId
            ? await links.FindAsync([userId, roleId], ct, new(IgnoreCache: true))
            : null;
        if (add) {
            if (current is not null) {
                return IdentityResult.Failed(ErrorDescriber.UserAlreadyInRole(normalizedRoleName));
            }

            await StageMembershipAddAsync(links, user, role, ct);
        } else {
            if (current is null) {
                return IdentityResult.Failed(ErrorDescriber.UserNotInRole(normalizedRoleName));
            }

            await StageMembershipRemoveAsync(links, current, ct);
        }

        return IdentityResult.Success;
    }

    private async Task StageMembershipAddAsync(IRepository<TUserRole> links, TUser user, TRole role, CancellationToken ct) {
        if (await links.AddAsync(CreateUserRole(user, role), ct) != MutationResult.Applied) {
            throw new InvalidOperationException("The membership addition was not staged.");
        }
    }

    private static async Task StageMembershipRemoveAsync(IRepository<TUserRole> links, TUserRole membership, CancellationToken ct) {
        if (await links.RemoveAsync(membership, ct) != MutationResult.Applied) {
            throw new InvalidOperationException("The membership removal was not staged.");
        }
    }

    private static InvalidOperationException RoleNotFound(string normalizedRoleName) {
        return new(string.Format(IdentityResources.GetResourceString(IdentityResources.NAMED_NOT_FOUND), "Role",
            normalizedRoleName));
    }

    public virtual async Task<IList<string>> GetRolesAsync(TUser user, CancellationToken ct = default) {
        ct.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        if (user is null) {
            throw new ArgumentNullException(nameof(user));
        }

        var roles = await UserRoleRepository
                         .ListAsync(q => q.Where(r => r.UserId == user.CanonicalName).Select(r => r.RoleId), ct)
                         .ToListAsync(ct);

        await using var repository = _services.GetRequiredService<IRepository<TRole>>();
        return await repository.ListAsync(q => q.Where(r => roles.Contains(r.CanonicalName!)
                                                              && r.DisplayName != null)
                                                    .Select(r => r.DisplayName!), ct)
                                    .ToListAsync(ct);
    }

    public virtual async Task<bool> IsInRoleAsync(
        TUser             user,
        string            normalizedRoleName,
        CancellationToken ct = default
    ) {
        ct.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        if (user is null) {
            throw new ArgumentNullException(nameof(user));
        }

        if (string.IsNullOrWhiteSpace(normalizedRoleName)) {
            throw new ArgumentNullException(nameof(normalizedRoleName));
        }

        var role = await FindRoleAsync(normalizedRoleName, ct);
        if (role is null) {
            return false;
        }

        var userRole = await FindUserRoleAsync(user.CanonicalName!, role.CanonicalName!, ct);

        return userRole is not null;
    }

    public virtual async Task<IList<TUser>> GetUsersInRoleAsync(
        string            normalizedRoleName,
        CancellationToken ct = default
    ) {
        ct.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        if (string.IsNullOrWhiteSpace(normalizedRoleName)) {
            throw new ArgumentNullException(nameof(normalizedRoleName));
        }

        var role = await FindRoleAsync(normalizedRoleName, ct);

        if (role is null) {
            return [];
        }

        return await GetUsersInRoleAsync(role, null, ct);
    }

    public virtual async Task<IList<TUser>> GetUsersInRoleAsync(
        SchemataRole role,
        IUnitOfWork? transaction,
        CancellationToken ct
    ) {
        await using var links = _services.GetRequiredService<IRepository<TUserRole>>();
        if (transaction is not null) {
            links.Join(transaction);
        }

        var queryOptions = new QueryOptions(IgnoreCache: transaction is not null);
        var users = await links.ListAsync(q => q.Where(link => link.RoleId == role.CanonicalName)
                                                .Select(link => link.UserId), ct, queryOptions).ToListAsync(ct);
        if (users.Count == 0) {
            return [];
        }

        await using var repository = _services.GetRequiredService<IRepository<TUser>>();
        if (transaction is not null) {
            repository.Join(transaction);
        }

        return await repository.ListAsync(q => q.Where(u => u.CanonicalName != null && users.Contains(u.CanonicalName)), ct, queryOptions)
                               .ToListAsync(ct);
    }

    #endregion

    #region IUserSecurityStampStore<TUser> Members

    public virtual Task SetSecurityStampAsync(TUser user, string stamp, CancellationToken ct = default) {
        ct.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        if (user is null) {
            throw new ArgumentNullException(nameof(user));
        }

        if (stamp is null) {
            throw new ArgumentNullException(nameof(stamp));
        }

        user.SecurityStamp = stamp;
        return Task.CompletedTask;
    }

    public virtual Task<string?> GetSecurityStampAsync(TUser user, CancellationToken ct = default) {
        ct.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        if (user is null) {
            throw new ArgumentNullException(nameof(user));
        }

        return Task.FromResult(user.SecurityStamp);
    }

    #endregion

    #region IUserTwoFactorRecoveryCodeStore<TUser> Members

    public virtual Task ReplaceCodesAsync(
        TUser               user,
        IEnumerable<string> recoveryCodes,
        CancellationToken   ct = default
    ) {
        var mergedCodes = string.Join(";", recoveryCodes);
        return SetTokenAsync(user, InternalLoginProvider, RecoveryCodeTokenName, mergedCodes, ct);
    }

    public virtual async Task<bool> RedeemCodeAsync(TUser user, string code, CancellationToken ct = default) {
        ct.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        if (user is null) {
            throw new ArgumentNullException(nameof(user));
        }

        if (string.IsNullOrEmpty(code)) {
            throw new ArgumentNullException(nameof(code));
        }

        var entry = await FindTokenAsync(user, InternalLoginProvider, RecoveryCodeTokenName, ct);
        if (entry is not { Value: { } stored }) {
            return false;
        }

        var splitCodes = stored.Split(';');
        if (!splitCodes.Contains(code)) {
            return false;
        }

        // One compare-and-update through the Timestamp register: a concurrent redemption of
        // the same code loses the stamp and reports failure instead of double-spending.
        entry.Value = string.Join(";", splitCodes.Where(s => s != code));
        try {
            await using var transaction = UserTokensRepository.Begin();
            if (await UserTokensRepository.UpdateAsync(entry, ct) != MutationResult.Applied) {
                return false;
            }
            await transaction.CommitAsync(ct);
        } catch (AbortedException) {
            return false;
        }

        return true;
    }

    public virtual async Task<int> CountCodesAsync(TUser user, CancellationToken ct = default) {
        ct.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        if (user is null) {
            throw new ArgumentNullException(nameof(user));
        }

        var mergedCodes = await GetTokenAsync(user, InternalLoginProvider, RecoveryCodeTokenName, ct) ?? "";
        if (mergedCodes.Length == 0) {
            return 0;
        }

        return mergedCodes.AsSpan().Count(';') + 1;
    }

    #endregion

    #region IUserTwoFactorStore<TUser> Members

    public virtual Task SetTwoFactorEnabledAsync(TUser user, bool enabled, CancellationToken ct = default) {
        ct.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        if (user is null) {
            throw new ArgumentNullException(nameof(user));
        }

        user.TwoFactorEnabled = enabled;
        return Task.CompletedTask;
    }

    public virtual Task<bool> GetTwoFactorEnabledAsync(TUser user, CancellationToken ct = default) {
        ct.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        if (user is null) {
            throw new ArgumentNullException(nameof(user));
        }

        return Task.FromResult(user.TwoFactorEnabled);
    }

    #endregion

    /// <summary>
    ///     Creates a user claim entity from a user and claim.
    /// </summary>
    protected virtual TUserClaim CreateUserClaim(TUser user, Claim claim) {
        var userClaim = new TUserClaim { UserId = user.CanonicalName! };
        userClaim.InitializeFromClaim(claim);
        return userClaim;
    }

    /// <summary>
    ///     Creates a user login entity from a user and external login.
    /// </summary>
    protected virtual TUserLogin CreateUserLogin(TUser user, UserLoginInfo login) {
        return new() {
            UserId              = user.CanonicalName!,
            ProviderKey         = login.ProviderKey,
            LoginProvider       = login.LoginProvider,
            ProviderDisplayName = login.ProviderDisplayName,
        };
    }

    /// <summary>
    ///     Creates a user token entity from a user, login provider, token name, and token value.
    /// </summary>
    protected virtual TUserToken CreateUserToken(
        TUser   user,
        string  loginProvider,
        string  name,
        string? value
    ) {
        return new() {
            UserId        = user.CanonicalName!,
            LoginProvider = loginProvider,
            Name          = name,
            Value         = value,
        };
    }

    /// <summary>
    ///     Creates a user-role link entity from a user and role.
    /// </summary>
    protected virtual TUserRole CreateUserRole(TUser user, TRole role) {
        return new() { UserId = user.CanonicalName!, RoleId = role.CanonicalName! };
    }

    /// <summary>
    ///     Finds a role by normalized role name.
    /// </summary>
    protected virtual async Task<TRole?> FindRoleAsync(string normalizedRoleName, CancellationToken ct, IUnitOfWork? transaction = null) {
        await using var roles = _services.GetRequiredService<IRepository<TRole>>();
        if (transaction is not null) {
            roles.Join(transaction);
        }

        return await roles.SingleOrDefaultAsync(q => q.Where(r => r.NormalizedName == normalizedRoleName), ct,
            new(IgnoreCache: transaction is not null));
    }


    /// <summary>
    ///     Finds a user-role link by user and role identifiers.
    /// </summary>
    protected virtual async Task<TUserRole?> FindUserRoleAsync(string userId, string roleId, CancellationToken ct) {
        return await UserRoleRepository.FindAsync([userId, roleId], ct);
    }

    /// <summary>
    ///     Finds a user by identifier.
    /// </summary>
    protected virtual async Task<TUser?> FindUserAsync(string userId, CancellationToken ct) {
        await using var users = _services.GetRequiredService<IRepository<TUser>>();
        return await users.SingleOrDefaultAsync(q => q.Where(u => u.CanonicalName == userId), ct);
    }

    /// <summary>
    ///     Finds a user login by user identifier, login provider, and provider key.
    /// </summary>
    protected virtual async Task<TUserLogin?> FindUserLoginAsync(
        string            userId,
        string            loginProvider,
        string            providerKey,
        CancellationToken ct
    ) {
        return await UserLoginsRepository.SingleOrDefaultAsync(
            q => q.Where(l => l.UserId.Equals(userId)
                           && l.LoginProvider == loginProvider
                           && l.ProviderKey == providerKey), ct);
    }

    /// <summary>
    ///     Finds a user login by login provider and provider key.
    /// </summary>
    protected virtual async Task<TUserLogin?> FindUserLoginAsync(
        string            loginProvider,
        string            providerKey,
        CancellationToken ct
    ) {
        return await UserLoginsRepository.FindAsync([loginProvider, providerKey], ct);
    }

    /// <summary>
    ///     Finds a user token by user, login provider, and token name.
    /// </summary>
    protected virtual async Task<TUserToken?> FindTokenAsync(
        TUser             user,
        string            loginProvider,
        string            name,
        CancellationToken ct
    ) {
        return await UserTokensRepository.FindAsync([user.CanonicalName!, loginProvider, name], ct);
    }

    /// <summary>
    ///     Throws when the store has been disposed.
    /// </summary>
    protected virtual void ThrowIfDisposed() {
        if (!_disposed) {
            return;
        }

        throw new ObjectDisposedException(GetType().Name);
    }
}
