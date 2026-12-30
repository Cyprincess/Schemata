using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions;
using Schemata.Abstractions.Exceptions;
using Schemata.Common;
using Schemata.Dispatch;
using Schemata.Identity.Foundation.Commands;
using Schemata.Identity.Foundation.Queries;
using Schemata.Identity.Skeleton;
using Schemata.Identity.Skeleton.Claims;
using Schemata.Identity.Skeleton.Entities;
using Schemata.Identity.Skeleton.Json;
using Schemata.Identity.Skeleton.Models;
using static Schemata.Abstractions.SchemataConstants;

namespace Schemata.Identity.Foundation;

internal static class IdentityWireJson
{
    public static readonly JsonSerializerOptions Options = CreateOptions();

    private static JsonSerializerOptions CreateOptions() {
        var options = new JsonSerializerOptions {
            PropertyNameCaseInsensitive = true,
            DictionaryKeyPolicy         = null,
        };
        SchemataJson.ConfigureDefaults(options);
        options.Converters.Add(ClaimStoreJsonConverter.Instance);
        options.MakeReadOnly(populateMissingResolver: true);
        return options;
    }
}

/// <summary>
///     Contributes fixed Identity request contracts matching the exact unkeyed handler checks
///     performed by <c>IdentityControllerConvention</c> without instantiating handlers.
/// </summary>
internal sealed class IdentityContractContributor<TUser> : IRequestContractContributor
    where TUser : SchemataUser, new()
{
    public IEnumerable<RequestContract> GetContracts(IServiceProviderIsService installed) {
        if (installed.IsService(typeof(IRequestHandler<RegisterUserRequest<TUser>, SignInDecision>))) {
            yield return new RequestContract<RegisterUserRequest<TUser>, SignInDecision>(SchemataIdentityConstants.Contracts.Register);
        }

        if (installed.IsService(typeof(IRequestHandler<ConfirmUserRequest<TUser>, IdentityResult<Unit>>))) {
            yield return new RequestContract<ConfirmUserRequest<TUser>, IdentityResult<Unit>>(SchemataIdentityConstants.Contracts.Confirm);
        }

        if (installed.IsService(typeof(IRequestHandler<SendUserConfirmationCodeRequest<TUser>, IdentityResult<Unit>>))) {
            yield return new RequestContract<SendUserConfirmationCodeRequest<TUser>, IdentityResult<Unit>>(SchemataIdentityConstants.Contracts.SendConfirmation);
        }

        if (installed.IsService(typeof(IRequestHandler<ForgotUserPasswordRequest<TUser>, IdentityResult<Unit>>))) {
            yield return new RequestContract<ForgotUserPasswordRequest<TUser>, IdentityResult<Unit>>(SchemataIdentityConstants.Contracts.ForgotPassword);
        }

        if (installed.IsService(typeof(IRequestHandler<ResetUserPasswordRequest<TUser>, IdentityResult<Unit>>))) {
            yield return new RequestContract<ResetUserPasswordRequest<TUser>, IdentityResult<Unit>>(SchemataIdentityConstants.Contracts.ResetPassword);
        }

        if (installed.IsService(typeof(IRequestHandler<ChangeUserEmailRequest<TUser>, IdentityResult<Unit>>))) {
            yield return new RequestContract<ChangeUserEmailRequest<TUser>, IdentityResult<Unit>>(SchemataIdentityConstants.Contracts.ChangeEmail);
        }

        if (installed.IsService(typeof(IRequestHandler<ChangeUserPhoneRequest<TUser>, IdentityResult<Unit>>))) {
            yield return new RequestContract<ChangeUserPhoneRequest<TUser>, IdentityResult<Unit>>(SchemataIdentityConstants.Contracts.ChangePhone);
        }

        if (installed.IsService(typeof(IRequestHandler<ChangeUserPasswordRequest<TUser>, IdentityResult<Unit>>))) {
            yield return new RequestContract<ChangeUserPasswordRequest<TUser>, IdentityResult<Unit>>(SchemataIdentityConstants.Contracts.ChangePassword);
        }

        if (installed.IsService(typeof(IRequestHandler<GetUserAuthenticatorRequest<TUser>, IdentityResult<AuthenticatorResponse>>))) {
            yield return new RequestContract<GetUserAuthenticatorRequest<TUser>, IdentityResult<AuthenticatorResponse>>(SchemataIdentityConstants.Contracts.GetAuthenticator);
        }

        if (installed.IsService(typeof(IRequestHandler<EnrollUserAuthenticatorRequest<TUser>, IdentityResult<Unit>>))) {
            yield return new RequestContract<EnrollUserAuthenticatorRequest<TUser>, IdentityResult<Unit>>(SchemataIdentityConstants.Contracts.EnrollAuthenticator);
        }

        if (installed.IsService(typeof(IRequestHandler<DowngradeUserAuthenticatorRequest<TUser>, IdentityResult<Unit>>))) {
            yield return new RequestContract<DowngradeUserAuthenticatorRequest<TUser>, IdentityResult<Unit>>(SchemataIdentityConstants.Contracts.DowngradeAuthenticator);
        }
    }
}

internal sealed class LoginUserRequestCodec<TUser> : IRequestCodec<LoginUserRequest<TUser>, SignInDecision>
    where TUser : SchemataUser, new()
{
    public JsonElement EncodeRequest(LoginUserRequest<TUser> request) {
        var wire = new WireLoginRequest(request.Request, request.RememberedTwoFactorUserId);
        return JsonSerializer.SerializeToElement(wire, IdentityWireJson.Options);
    }

    public LoginUserRequest<TUser> DecodeRequest(JsonElement body, ClaimsPrincipal? principal) {
        var wire = body.Deserialize<WireLoginRequest>(IdentityWireJson.Options)
                ?? throw new InvalidDataException("Invalid login request.");
        return new LoginUserRequest<TUser>(wire.Request, principal, wire.RememberedTwoFactorUserId);
    }

    public JsonElement EncodeResponse(SignInDecision response) => WireSignInDecision.Encode(response);

    public SignInDecision DecodeResponse(JsonElement body) => WireSignInDecision.Decode(body);

    private sealed record WireLoginRequest(LoginRequest Request, string? RememberedTwoFactorUserId);
}

internal sealed record WireSignInDecision(
    [property: JsonRequired] IdentityStatus Status,
    RequestIdentity? Principal,
    string?          PendingUserId,
    bool             ClearSecondFactor,
    bool             UseCookies
)
{
    public static JsonElement Encode(SignInDecision response) => JsonSerializer.SerializeToElement(
        new WireSignInDecision(response.Status, RequestIdentity.Capture(response.Principal), response.PendingUserId,
            response.ClearSecondFactor, response.UseCookies), IdentityWireJson.Options);

    public static SignInDecision Decode(JsonElement body) {
        var wire = body.Deserialize<WireSignInDecision>(IdentityWireJson.Options)
                ?? throw new InvalidDataException("Invalid sign-in decision.");
        if (wire.Status is not (IdentityStatus.Success or IdentityStatus.Challenge)
         || wire is { Status: IdentityStatus.Success, Principal: null }) {
            throw new InvalidDataException("Invalid sign-in decision.");
        }

        return new SignInDecision(wire.Status, wire.Principal?.Restore(), wire.PendingUserId,
            wire.ClearSecondFactor, wire.UseCookies);
    }
}

internal sealed class RefreshUserRequestCodec<TUser> : IRequestCodec<RefreshUserRequest<TUser>, IdentityResult<ClaimsPrincipal>>
    where TUser : SchemataUser, new()
{
    public JsonElement EncodeRequest(RefreshUserRequest<TUser> request) {
        WireTicket? ticket = null;
        if (request.Ticket is { } t) {
            Dictionary<string, string?>? items = null;
            if (t.Properties?.Items is { Count: > 0 } props) {
                items = new Dictionary<string, string?>(props, StringComparer.Ordinal);
            }

            ticket = new WireTicket(
                RequestIdentity.Capture(t.Principal),
                t.AuthenticationScheme,
                t.Properties?.IssuedUtc,
                t.Properties?.ExpiresUtc,
                items);
        }

        return JsonSerializer.SerializeToElement(new WireRefreshRequest(ticket), IdentityWireJson.Options);
    }

    public RefreshUserRequest<TUser> DecodeRequest(JsonElement body, ClaimsPrincipal? principal) {
        var wire = body.Deserialize<WireRefreshRequest>(IdentityWireJson.Options)
                ?? throw new InvalidDataException("Invalid refresh request.");

        AuthenticationTicket? ticket = null;
        if (wire.Ticket is { } wt && wt.Principal is not null && !string.IsNullOrEmpty(wt.Scheme)) {
            var props = new AuthenticationProperties(wt.Items ?? new Dictionary<string, string?>()) {
                IssuedUtc  = wt.IssuedUtc,
                ExpiresUtc = wt.ExpiresUtc,
            };
            ticket = new AuthenticationTicket(wt.Principal.Restore(), props, wt.Scheme);
        }

        return new RefreshUserRequest<TUser>(ticket, principal);
    }

    public JsonElement EncodeResponse(IdentityResult<ClaimsPrincipal> response) {
        var wire = new WirePrincipalResult(response.Status, RequestIdentity.Capture(response.Data));
        return JsonSerializer.SerializeToElement(wire, IdentityWireJson.Options);
    }

    public IdentityResult<ClaimsPrincipal> DecodeResponse(JsonElement body) {
        var wire = body.Deserialize<WirePrincipalResult>(IdentityWireJson.Options)
                ?? throw new InvalidDataException("Invalid identity result.");
        return wire.Status switch {
            IdentityStatus.Success   => IdentityResult<ClaimsPrincipal>.Success(wire.Principal?.Restore()),
            IdentityStatus.Challenge => IdentityResult<ClaimsPrincipal>.Challenge(),
            _                        => throw new InvalidDataException("Invalid identity status."),
        };
    }

    private sealed record WireTicket(
        RequestIdentity?             Principal,
        string                       Scheme,
        DateTimeOffset?              IssuedUtc,
        DateTimeOffset?              ExpiresUtc,
        Dictionary<string, string?>? Items
    );

    private sealed record WireRefreshRequest(WireTicket? Ticket);

    private sealed record WirePrincipalResult(IdentityStatus Status, RequestIdentity? Principal);
}

internal sealed class RegisterUserRequestCodec<TUser> : IRequestCodec<RegisterUserRequest<TUser>, SignInDecision>
    where TUser : SchemataUser, new()
{
    public JsonElement EncodeRequest(RegisterUserRequest<TUser> request) =>
        JsonSerializer.SerializeToElement(new WireBody(request.Request), IdentityWireJson.Options);

    public RegisterUserRequest<TUser> DecodeRequest(JsonElement body, ClaimsPrincipal? principal) {
        var wire = body.Deserialize<WireBody>(IdentityWireJson.Options)
                ?? throw new InvalidDataException("Invalid register request.");
        return new RegisterUserRequest<TUser>(wire.Request, principal);
    }

    public JsonElement EncodeResponse(SignInDecision response) => WireSignInDecision.Encode(response);

    public SignInDecision DecodeResponse(JsonElement body) => WireSignInDecision.Decode(body);

    private sealed record WireBody(RegisterRequest Request);
}

internal sealed class GetUserProfileCodec<TUser> : IRequestCodec<GetUserProfileQuery<TUser>, IdentityResult<ClaimsStore>>
    where TUser : SchemataUser, new()
{
    private static readonly JsonElement EmptyObject = ParseStatic("{}");

    public JsonElement EncodeRequest(GetUserProfileQuery<TUser> request) => EmptyObject;

    public GetUserProfileQuery<TUser> DecodeRequest(JsonElement body, ClaimsPrincipal? principal) =>
        new(principal);

    public JsonElement EncodeResponse(IdentityResult<ClaimsStore> response) =>
        JsonSerializer.SerializeToElement(new WireResult(response.Status, response.Data), IdentityWireJson.Options);

    public IdentityResult<ClaimsStore> DecodeResponse(JsonElement body) {
        var wire = body.Deserialize<WireResult>(IdentityWireJson.Options)
                ?? throw new InvalidDataException("Invalid profile result.");
        return wire.Status switch {
            IdentityStatus.Success   => IdentityResult<ClaimsStore>.Success(wire.Data),
            IdentityStatus.Challenge => IdentityResult<ClaimsStore>.Challenge(),
            _                        => throw new InvalidDataException("Invalid identity status."),
        };
    }

    private sealed record WireResult(IdentityStatus Status, ClaimsStore? Data);

    private static JsonElement ParseStatic(string json) {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }
}

internal sealed class GetUserAuthenticatorCodec<TUser> : IRequestCodec<GetUserAuthenticatorRequest<TUser>, IdentityResult<AuthenticatorResponse>>
    where TUser : SchemataUser, new()
{
    private static readonly JsonElement EmptyObject = ParseStatic("{}");

    public JsonElement EncodeRequest(GetUserAuthenticatorRequest<TUser> request) => EmptyObject;

    public GetUserAuthenticatorRequest<TUser> DecodeRequest(JsonElement body, ClaimsPrincipal? principal) =>
        new(principal);

    public JsonElement EncodeResponse(IdentityResult<AuthenticatorResponse> response) =>
        JsonSerializer.SerializeToElement(new WireResult(response.Status, response.Data), IdentityWireJson.Options);

    public IdentityResult<AuthenticatorResponse> DecodeResponse(JsonElement body) {
        var wire = body.Deserialize<WireResult>(IdentityWireJson.Options)
                ?? throw new InvalidDataException("Invalid authenticator result.");
        return wire.Status switch {
            IdentityStatus.Success   => IdentityResult<AuthenticatorResponse>.Success(wire.Data),
            IdentityStatus.Challenge => IdentityResult<AuthenticatorResponse>.Challenge(),
            _                        => throw new InvalidDataException("Invalid identity status."),
        };
    }

    private sealed record WireResult(IdentityStatus Status, AuthenticatorResponse? Data);

    private static JsonElement ParseStatic(string json) {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }
}

internal sealed class IdentityUnitRequestCodec<TRequest, TPayload>(
    Func<TRequest, TPayload>                 extract,
    Func<TPayload, ClaimsPrincipal?, TRequest> construct
) : IRequestCodec<TRequest, IdentityResult<Unit>>
    where TRequest : IRequest<IdentityResult<Unit>>, IRequestPrincipal
{
    public JsonElement EncodeRequest(TRequest request) =>
        JsonSerializer.SerializeToElement(new WireBody(extract(request)), IdentityWireJson.Options);

    public TRequest DecodeRequest(JsonElement body, ClaimsPrincipal? principal) {
        var wire = body.Deserialize<WireBody>(IdentityWireJson.Options)
                ?? throw new InvalidDataException("Invalid identity request.");
        return construct(wire.Request, principal);
    }

    public JsonElement EncodeResponse(IdentityResult<Unit> response) =>
        JsonSerializer.SerializeToElement(new WireUnitResult(response.Status,
            response.Status == IdentityStatus.Success ? UnitResponseCodec.Encode() : null), IdentityWireJson.Options);

    public IdentityResult<Unit> DecodeResponse(JsonElement body) {
        var wire = body.Deserialize<WireUnitResult>(IdentityWireJson.Options)
                ?? throw new InvalidDataException("Invalid identity result.");
        return wire.Status switch {
            IdentityStatus.Success   => IdentityResult<Unit>.Success(UnitResponseCodec.Decode(wire.Data.GetValueOrDefault())),
            IdentityStatus.Challenge => IdentityResult<Unit>.Challenge(),
            _                        => throw new InvalidDataException("Invalid identity status."),
        };
    }

    private sealed record WireBody(TPayload Request);
    private sealed record WireUnitResult(
        IdentityStatus Status,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] JsonElement? Data
    );
}

internal sealed class LoginCleanupException(SchemataException error)
    : SchemataException(error.Code, error.Status, innerException: error)
{
    public SchemataException Error { get; } = error;
}

internal sealed class IdentityFailureCodec : IRequestFailureCodec
{
    public RequestFailure? Encode(Exception error) {
        if (error is not LoginCleanupException cleanup) {
            return null;
        }

        var payload = new WireCleanupFailure(SchemataIdentityConstants.Contracts.LoginCleanup, PublicRequestFailure.Encode(cleanup.Error));
        return new RequestFailure(RequestFailureKinds.Domain, cleanup.Code, cleanup.Status,
            JsonSerializer.SerializeToElement(payload, IdentityWireJson.Options));
    }

    public Exception? Decode(RequestFailure failure) {
        if (!string.Equals(failure.Kind, RequestFailureKinds.Domain, StringComparison.Ordinal)
         || failure.Details.ValueKind != JsonValueKind.Object
         || !failure.Details.TryGetProperty("kind", out var kind)
         || kind.ValueKind != JsonValueKind.String
         || kind.GetString() != SchemataIdentityConstants.Contracts.LoginCleanup) {
            return null;
        }

        WireCleanupFailure? payload;
        try {
            payload = failure.Details.Deserialize<WireCleanupFailure>(IdentityWireJson.Options);
        } catch (JsonException) {
            return null;
        }

        return payload?.Error is { } projected
            && projected.Code == failure.Code && projected.Status == failure.Status
            && PublicRequestFailure.Decode(projected) is { } error
                ? new LoginCleanupException(error)
                : null;
    }

    private sealed record WireCleanupFailure(string Kind, RequestFailure Error);
}
