using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions;
using Schemata.Authorization.Foundation.Commands;
using Schemata.Authorization.Foundation.Queries;
using Schemata.Authorization.Foundation.Services;
using Schemata.Authorization.Skeleton;
using Schemata.Authorization.Skeleton.Models;
using Schemata.Authorization.Skeleton.Services;
using Schemata.Common;
using Schemata.Dispatch;
using static Schemata.Authorization.Skeleton.AuthorizationConstants;

namespace Schemata.Authorization.Foundation;

internal static class AuthorizationWireJson
{
    public static readonly JsonSerializerOptions Options = CreateOptions();

    public static readonly JsonElement EmptyObject = UnitResponseCodec.Encode();

    private static JsonSerializerOptions CreateOptions() {
        var options = new JsonSerializerOptions {
            PropertyNameCaseInsensitive = true,
            DictionaryKeyPolicy         = null,
        };
        SchemataJson.ConfigureDefaults(options);
        options.MakeReadOnly(populateMissingResolver: true);
        return options;
    }


}

/// <summary>
///     Contributes fixed Authorization request contracts matching the exact unkeyed
///     <see cref="IRequestHandler{TRequest, TResponse}" /> availability checks used by
///     <c>ConnectControllerConvention</c> without instantiating handlers or inspecting features.
/// </summary>
internal sealed class AuthorizationContractContributor : IRequestContractContributor
{
    public IEnumerable<RequestContract> GetContracts(IServiceProviderIsService installed) {
        if (installed.IsService(typeof(IRequestHandler<AuthorizeEndpointRequest, AuthorizationResult>))) {
            yield return new RequestContract<AuthorizeEndpointRequest, AuthorizationResult>(Contracts.Authorize);
        }

        if (installed.IsService(typeof(IRequestHandler<TokenEndpointRequest, AuthorizationResult>))) {
            yield return new RequestContract<TokenEndpointRequest, AuthorizationResult>(Contracts.Token);
        }

        if (installed.IsService(typeof(IRequestHandler<CheckSessionEndpointRequest, string>))) {
            yield return new RequestContract<CheckSessionEndpointRequest, string>(Contracts.CheckSession);
        }

        if (installed.IsService(typeof(IRequestHandler<EndSessionEndpointRequest, AuthorizationResult>))) {
            yield return new RequestContract<EndSessionEndpointRequest, AuthorizationResult>(Contracts.EndSession);
        }

        if (installed.IsService(typeof(IRequestHandler<DeviceAuthorizeEndpointRequest, AuthorizationResult>))) {
            yield return new RequestContract<DeviceAuthorizeEndpointRequest, AuthorizationResult>(Contracts.DeviceAuthorize);
        }

        if (installed.IsService(typeof(IRequestHandler<ParEndpointRequest, AuthorizationResult>))) {
            yield return new RequestContract<ParEndpointRequest, AuthorizationResult>(Contracts.Par);
        }

        if (installed.IsService(typeof(IRequestHandler<RevokeEndpointRequest, Unit>))) {
            yield return new RequestContract<RevokeEndpointRequest, Unit>(Contracts.Revoke);
        }

        if (installed.IsService(typeof(IRequestHandler<InteractionApproveRequest, AuthorizationResult>))) {
            yield return new RequestContract<InteractionApproveRequest, AuthorizationResult>(Contracts.InteractionApprove);
        }

        if (installed.IsService(typeof(IRequestHandler<InteractionDenyRequest, Unit>))) {
            yield return new RequestContract<InteractionDenyRequest, Unit>(Contracts.InteractionDeny);
        }

        if (installed.IsService(typeof(IRequestHandler<InteractionDetailsQuery, AuthorizationResult>))) {
            yield return new RequestContract<InteractionDetailsQuery, AuthorizationResult>(Contracts.InteractionDetails);
        }

        if (installed.IsService(typeof(IRequestHandler<IntrospectionEndpointQuery, IntrospectionResponse>))) {
            yield return new RequestContract<IntrospectionEndpointQuery, IntrospectionResponse>(Contracts.Introspect);
        }

        if (installed.IsService(typeof(IRequestHandler<UserInfoEndpointQuery, AuthorizationResult>))) {
            yield return new RequestContract<UserInfoEndpointQuery, AuthorizationResult>(Contracts.UserInfo);
        }

        if (installed.IsService(typeof(IRequestHandler<RegisterEndpointQuery, RegistrationResponse>))) {
            yield return new RequestContract<RegisterEndpointQuery, RegistrationResponse>(Contracts.Register);
        }

        if (installed.IsService(typeof(IRequestHandler<RegisterReadQuery, RegistrationResponse?>))) {
            yield return new RequestContract<RegisterReadQuery, RegistrationResponse?>(Contracts.RegisterRead);
        }

        if (installed.IsService(typeof(IRequestHandler<RegisterReplaceQuery, RegistrationResponse?>))) {
            yield return new RequestContract<RegisterReplaceQuery, RegistrationResponse?>(Contracts.RegisterReplace);
        }

        if (installed.IsService(typeof(IRequestHandler<RegisterDeleteQuery, bool>))) {
            yield return new RequestContract<RegisterDeleteQuery, bool>(Contracts.RegisterDelete);
        }
    }
}

internal sealed class AuthorizationResultWire(AuthorizationJsonProjection projection)
{
    public JsonElement Encode(AuthorizationResult result, bool userInfo = false) {
        var ops   = result.BrowserOperations.Count == 0 ? null : result.BrowserOperations;
        var state = result.SessionState;

        WireAuthorizationResult wire = result.Status switch {
            AuthorizationStatus.SignIn => new WireAuthorizationResult(
                Kind: "sign_in",
                Principal: RequestIdentity.Capture(result.Principal),
                Properties: result.Properties is { Count: > 0 } p
                    ? new Dictionary<string, string?>(p, StringComparer.Ordinal)
                    : null,
                BrowserOperations: ops,
                SessionState: state),
            AuthorizationStatus.Redirect => new WireAuthorizationResult(
                Kind: "redirect",
                RedirectUri: result.RedirectUri,
                BrowserOperations: ops,
                SessionState: state),
            AuthorizationStatus.Challenge => new WireAuthorizationResult(
                Kind: "challenge",
                Scheme: result.Data as string,
                BrowserOperations: ops,
                SessionState: state),
            AuthorizationStatus.Content => EncodeContent(result.Data, ops, state, userInfo),
            _ => throw new InvalidOperationException($"Unsupported authorization status '{result.Status}'."),
        };

        return JsonSerializer.SerializeToElement(wire, AuthorizationWireJson.Options);
    }

    public static AuthorizationResult Decode(JsonElement body) {
        var wire = body.Deserialize<WireAuthorizationResult>(AuthorizationWireJson.Options)
                ?? throw new InvalidDataException("Invalid authorization result.");
        if (wire.BrowserOperations?.Any(op => op is null || !Enum.IsDefined(op.Kind)) == true) {
            throw new InvalidDataException("Invalid authorization browser operation.");
        }

        var result = wire.Kind switch {
            "sign_in" when wire.Principal is not null =>
                AuthorizationResult.SignIn(wire.Principal.Restore(), wire.Properties),
            "redirect" when !string.IsNullOrWhiteSpace(wire.RedirectUri) =>
                AuthorizationResult.Redirect(wire.RedirectUri),
            "challenge" =>
                AuthorizationResult.Challenge(wire.Scheme),
            "content" => DecodeContent(wire),
            _ => throw new InvalidDataException($"Unsupported authorization result kind '{wire.Kind}'."),
        };

        return result.WithBrowserOutcome(wire.BrowserOperations ?? [], wire.SessionState);
    }

    private WireAuthorizationResult EncodeContent(
        object?                                 data,
        IReadOnlyList<BrowserSessionOperation>? ops,
        string?                                 state,
        bool                                    userInfo
    ) => data switch {
        null => new WireAuthorizationResult(
            Kind: "content",
            ContentKind: "empty",
            BrowserOperations: ops,
            SessionState: state),
        UserInfoJwt jwt => new WireAuthorizationResult(
            Kind: "content",
            ContentKind: "userinfo_jwt",
            Text: jwt.Value,
            BrowserOperations: ops,
            SessionState: state),
        LogoutPage page => new WireAuthorizationResult(
            Kind: "content",
            ContentKind: "logout_page",
            Text: page.Html,
            BrowserOperations: ops,
            SessionState: state),
        PushedAuthorizationResponse pushed => new WireAuthorizationResult(
            Kind: "content",
            ContentKind: "pushed_authorization",
            Data: projection.Project(pushed, userInfo: false),
            BrowserOperations: ops,
            SessionState: state),
        _ => new WireAuthorizationResult(
            Kind: "content",
            ContentKind: "json",
            Data: projection.Project(data, userInfo),
            BrowserOperations: ops,
            SessionState: state),
    };

    private static AuthorizationResult DecodeContent(WireAuthorizationResult wire) => wire.ContentKind switch {
        "empty" => AuthorizationResult.Content(null),
        "userinfo_jwt" when wire.Text is not null => AuthorizationResult.Content(new UserInfoJwt(wire.Text)),
        "logout_page" when wire.Text is not null => AuthorizationResult.Content(new LogoutPage(wire.Text)),
        "pushed_authorization" when wire.Data.ValueKind != JsonValueKind.Undefined =>
            AuthorizationResult.Content(new PushedAuthorizationContent(wire.Data)),
        "json" when wire.Data.ValueKind != JsonValueKind.Undefined =>
            AuthorizationResult.Content(wire.Data),
        _ => throw new InvalidDataException($"Unsupported authorization content kind '{wire.ContentKind}'."),
    };

    private sealed record WireAuthorizationResult(
        string                                  Kind,
        RequestIdentity?                        Principal         = null,
        Dictionary<string, string?>?            Properties        = null,
        string?                                 RedirectUri       = null,
        string?                                 Scheme            = null,
        string?                                 ContentKind       = null,
        string?                                 Text              = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        JsonElement                             Data              = default,
        IReadOnlyList<BrowserSessionOperation>? BrowserOperations = null,
        string?                                 SessionState      = null
    );
}

internal sealed class AuthorizeEndpointRequestCodec(AuthorizationResultWire resultWire) : IRequestCodec<AuthorizeEndpointRequest, AuthorizationResult>
{
    public JsonElement EncodeRequest(AuthorizeEndpointRequest request) =>
        JsonSerializer.SerializeToElement(
            new WireAuthorize(request.Request, request.Browser, request.HostTicket),
            AuthorizationWireJson.Options);

    public AuthorizeEndpointRequest DecodeRequest(JsonElement body, ClaimsPrincipal? principal) {
        var wire = body.Deserialize<WireAuthorize>(AuthorizationWireJson.Options)
                ?? throw new InvalidDataException("Invalid authorize request.");
        return new AuthorizeEndpointRequest(wire.Request, principal, wire.Browser, wire.HostTicket);
    }

    public JsonElement EncodeResponse(AuthorizationResult response) => resultWire.Encode(response);

    public AuthorizationResult DecodeResponse(JsonElement body) => AuthorizationResultWire.Decode(body);

    private sealed record WireAuthorize(
        AuthorizeRequest    Request,
        BrowserSession?     Browser,
        HostTicketEvidence? HostTicket
    );
}

internal sealed class TokenEndpointRequestCodec(AuthorizationResultWire resultWire, ClientAuthenticationHeaders headers) : IRequestCodec<TokenEndpointRequest, AuthorizationResult>
{
    public JsonElement EncodeRequest(TokenEndpointRequest request) =>
        JsonSerializer.SerializeToElement(
            new WireToken(request.Request, headers.Project(request.Headers, includeDpop: true)),
            AuthorizationWireJson.Options);

    public TokenEndpointRequest DecodeRequest(JsonElement body, ClaimsPrincipal? principal) {
        var wire = body.Deserialize<WireToken>(AuthorizationWireJson.Options)
                ?? throw new InvalidDataException("Invalid token request.");
        return new TokenEndpointRequest(wire.Request, headers.Project(wire.Headers, includeDpop: true)) {
            Principal = principal,
        };
    }

    public JsonElement EncodeResponse(AuthorizationResult response) => resultWire.Encode(response);

    public AuthorizationResult DecodeResponse(JsonElement body) => AuthorizationResultWire.Decode(body);

    private sealed record WireToken(TokenRequest Request, Dictionary<string, List<string?>>? Headers);
}

internal sealed class CheckSessionEndpointRequestCodec : IRequestCodec<CheckSessionEndpointRequest, string>
{
    public JsonElement EncodeRequest(CheckSessionEndpointRequest request) =>
        JsonSerializer.SerializeToElement(new WireCheckSession(request.CookieName), AuthorizationWireJson.Options);

    public CheckSessionEndpointRequest DecodeRequest(JsonElement body, ClaimsPrincipal? principal) {
        var wire = body.Deserialize<WireCheckSession>(AuthorizationWireJson.Options)
                ?? throw new InvalidDataException("Invalid check-session request.");
        return new CheckSessionEndpointRequest(wire.CookieName);
    }

    public JsonElement EncodeResponse(string response) =>
        JsonSerializer.SerializeToElement(response, AuthorizationWireJson.Options);

    public string DecodeResponse(JsonElement body) =>
        body.ValueKind == JsonValueKind.String
            ? body.GetString() ?? string.Empty
            : throw new InvalidDataException("Invalid check-session response.");

    private sealed record WireCheckSession(string CookieName);
}

internal sealed class EndSessionEndpointRequestCodec(AuthorizationResultWire resultWire) : IRequestCodec<EndSessionEndpointRequest, AuthorizationResult>
{
    public JsonElement EncodeRequest(EndSessionEndpointRequest request) =>
        JsonSerializer.SerializeToElement(
            new WireEndSession(request.Request, request.Browser, request.HostTicket),
            AuthorizationWireJson.Options);

    public EndSessionEndpointRequest DecodeRequest(JsonElement body, ClaimsPrincipal? principal) {
        var wire = body.Deserialize<WireEndSession>(AuthorizationWireJson.Options)
                ?? throw new InvalidDataException("Invalid end-session request.");
        return new EndSessionEndpointRequest(wire.Request, principal, wire.Browser, wire.HostTicket);
    }

    public JsonElement EncodeResponse(AuthorizationResult response) => resultWire.Encode(response);

    public AuthorizationResult DecodeResponse(JsonElement body) => AuthorizationResultWire.Decode(body);

    private sealed record WireEndSession(
        EndSessionRequest   Request,
        BrowserSession?     Browser,
        HostTicketEvidence? HostTicket
    );
}

internal sealed class DeviceAuthorizeEndpointRequestCodec(AuthorizationResultWire resultWire, ClientAuthenticationHeaders headers) : IRequestCodec<DeviceAuthorizeEndpointRequest, AuthorizationResult>
{
    public JsonElement EncodeRequest(DeviceAuthorizeEndpointRequest request) =>
        JsonSerializer.SerializeToElement(
            new WireDevice(request.Request, headers.Project(request.Headers, includeDpop: false)),
            AuthorizationWireJson.Options);

    public DeviceAuthorizeEndpointRequest DecodeRequest(JsonElement body, ClaimsPrincipal? principal) {
        var wire = body.Deserialize<WireDevice>(AuthorizationWireJson.Options)
                ?? throw new InvalidDataException("Invalid device authorize request.");
        return new DeviceAuthorizeEndpointRequest(wire.Request, headers.Project(wire.Headers, includeDpop: false)) {
            Principal = principal,
        };
    }

    public JsonElement EncodeResponse(AuthorizationResult response) => resultWire.Encode(response);

    public AuthorizationResult DecodeResponse(JsonElement body) => AuthorizationResultWire.Decode(body);

    private sealed record WireDevice(DeviceAuthorizeRequest Request, Dictionary<string, List<string?>>? Headers);
}

internal sealed class ParEndpointRequestCodec(AuthorizationResultWire resultWire, ClientAuthenticationHeaders headers) : IRequestCodec<ParEndpointRequest, AuthorizationResult>
{
    public JsonElement EncodeRequest(ParEndpointRequest request) =>
        JsonSerializer.SerializeToElement(
            new WirePar(request.Request, request.Form, headers.Project(request.Headers, includeDpop: true)),
            AuthorizationWireJson.Options);

    public ParEndpointRequest DecodeRequest(JsonElement body, ClaimsPrincipal? principal) {
        var wire = body.Deserialize<WirePar>(AuthorizationWireJson.Options)
                ?? throw new InvalidDataException("Invalid PAR request.");
        return new ParEndpointRequest(wire.Request, wire.Form ?? new(), headers.Project(wire.Headers, includeDpop: true)) {
            Principal = principal,
        };
    }

    public JsonElement EncodeResponse(AuthorizationResult response) => resultWire.Encode(response);

    public AuthorizationResult DecodeResponse(JsonElement body) => AuthorizationResultWire.Decode(body);

    private sealed record WirePar(
        AuthorizeRequest                   Request,
        Dictionary<string, List<string?>>? Form,
        Dictionary<string, List<string?>>? Headers
    );
}

internal sealed class RevokeEndpointRequestCodec(ClientAuthenticationHeaders headers) : IRequestCodec<RevokeEndpointRequest, Unit>
{
    public JsonElement EncodeRequest(RevokeEndpointRequest request) =>
        JsonSerializer.SerializeToElement(
            new WireRevoke(request.Request, headers.Project(request.Headers, includeDpop: false)),
            AuthorizationWireJson.Options);

    public RevokeEndpointRequest DecodeRequest(JsonElement body, ClaimsPrincipal? principal) {
        var wire = body.Deserialize<WireRevoke>(AuthorizationWireJson.Options)
                ?? throw new InvalidDataException("Invalid revoke request.");
        return new RevokeEndpointRequest(wire.Request, headers.Project(wire.Headers, includeDpop: false)) {
            Principal = principal,
        };
    }

    public JsonElement EncodeResponse(Unit response) => UnitResponseCodec.Encode();

    public Unit DecodeResponse(JsonElement body) => UnitResponseCodec.Decode(body);

    private sealed record WireRevoke(RevokeRequest Request, Dictionary<string, List<string?>>? Headers);
}

internal sealed class InteractionApproveRequestCodec(AuthorizationResultWire resultWire) : IRequestCodec<InteractionApproveRequest, AuthorizationResult>
{
    public JsonElement EncodeRequest(InteractionApproveRequest request) =>
        JsonSerializer.SerializeToElement(
            new WireApprove(request.Request, request.Issuer, request.Browser, request.HostTicket),
            AuthorizationWireJson.Options);

    public InteractionApproveRequest DecodeRequest(JsonElement body, ClaimsPrincipal? principal) {
        var wire = body.Deserialize<WireApprove>(AuthorizationWireJson.Options)
                ?? throw new InvalidDataException("Invalid interaction approve request.");
        return new InteractionApproveRequest(wire.Request, principal, wire.Issuer, wire.Browser, wire.HostTicket);
    }

    public JsonElement EncodeResponse(AuthorizationResult response) => resultWire.Encode(response);

    public AuthorizationResult DecodeResponse(JsonElement body) => AuthorizationResultWire.Decode(body);

    private sealed record WireApprove(
        InteractRequest     Request,
        string              Issuer,
        BrowserSession?     Browser,
        HostTicketEvidence? HostTicket
    );
}

internal sealed class InteractionDenyRequestCodec : IRequestCodec<InteractionDenyRequest, Unit>
{
    public JsonElement EncodeRequest(InteractionDenyRequest request) =>
        JsonSerializer.SerializeToElement(new WireDeny(request.Request, request.BrowserState), AuthorizationWireJson.Options);

    public InteractionDenyRequest DecodeRequest(JsonElement body, ClaimsPrincipal? principal) {
        var wire = body.Deserialize<WireDeny>(AuthorizationWireJson.Options)
                ?? throw new InvalidDataException("Invalid interaction deny request.");
        return new InteractionDenyRequest(wire.Request, wire.BrowserState) { Principal = principal };
    }

    public JsonElement EncodeResponse(Unit response) => UnitResponseCodec.Encode();

    public Unit DecodeResponse(JsonElement body) => UnitResponseCodec.Decode(body);

    private sealed record WireDeny(InteractRequest Request, string? BrowserState);
}

internal sealed class InteractionDetailsQueryCodec(AuthorizationResultWire resultWire) : IRequestCodec<InteractionDetailsQuery, AuthorizationResult>
{
    public JsonElement EncodeRequest(InteractionDetailsQuery request) =>
        JsonSerializer.SerializeToElement(new WireDetails(request.Request, request.Issuer), AuthorizationWireJson.Options);

    public InteractionDetailsQuery DecodeRequest(JsonElement body, ClaimsPrincipal? principal) {
        var wire = body.Deserialize<WireDetails>(AuthorizationWireJson.Options)
                ?? throw new InvalidDataException("Invalid interaction details query.");
        return new InteractionDetailsQuery(wire.Request, wire.Issuer) { Principal = principal };
    }

    public JsonElement EncodeResponse(AuthorizationResult response) => resultWire.Encode(response);

    public AuthorizationResult DecodeResponse(JsonElement body) => AuthorizationResultWire.Decode(body);

    private sealed record WireDetails(InteractRequest Request, string Issuer);
}

internal sealed class IntrospectionEndpointQueryCodec(ClientAuthenticationHeaders headers) : IRequestCodec<IntrospectionEndpointQuery, IntrospectionResponse>
{
    public JsonElement EncodeRequest(IntrospectionEndpointQuery request) =>
        JsonSerializer.SerializeToElement(
            new WireIntrospect(request.Request, headers.Project(request.Headers, includeDpop: false)),
            AuthorizationWireJson.Options);

    public IntrospectionEndpointQuery DecodeRequest(JsonElement body, ClaimsPrincipal? principal) {
        var wire = body.Deserialize<WireIntrospect>(AuthorizationWireJson.Options)
                ?? throw new InvalidDataException("Invalid introspection query.");
        return new IntrospectionEndpointQuery(wire.Request, headers.Project(wire.Headers, includeDpop: false)) {
            Principal = principal,
        };
    }

    public JsonElement EncodeResponse(IntrospectionResponse response) =>
        JsonSerializer.SerializeToElement(response, AuthorizationWireJson.Options);

    public IntrospectionResponse DecodeResponse(JsonElement body) =>
        body.Deserialize<IntrospectionResponse>(AuthorizationWireJson.Options)
     ?? throw new InvalidDataException("Invalid introspection response.");

    private sealed record WireIntrospect(IntrospectRequest Request, Dictionary<string, List<string?>>? Headers);
}

internal sealed class UserInfoEndpointQueryCodec(AuthorizationResultWire resultWire) : IRequestCodec<UserInfoEndpointQuery, AuthorizationResult>
{
    public JsonElement EncodeRequest(UserInfoEndpointQuery request) => AuthorizationWireJson.EmptyObject;

    public UserInfoEndpointQuery DecodeRequest(JsonElement body, ClaimsPrincipal? principal) => new(principal);

    public JsonElement EncodeResponse(AuthorizationResult response) => resultWire.Encode(response, userInfo: true);

    public AuthorizationResult DecodeResponse(JsonElement body) => AuthorizationResultWire.Decode(body);
}

internal sealed class RegisterEndpointQueryCodec : IRequestCodec<RegisterEndpointQuery, RegistrationResponse>
{
    public JsonElement EncodeRequest(RegisterEndpointQuery request) =>
        JsonSerializer.SerializeToElement(new WireRegister(request.Request, request.BearerToken), AuthorizationWireJson.Options);

    public RegisterEndpointQuery DecodeRequest(JsonElement body, ClaimsPrincipal? principal) {
        var wire = body.Deserialize<WireRegister>(AuthorizationWireJson.Options)
                ?? throw new InvalidDataException("Invalid registration request.");
        return new RegisterEndpointQuery(wire.Request, wire.BearerToken);
    }

    public JsonElement EncodeResponse(RegistrationResponse response) =>
        JsonSerializer.SerializeToElement(response, AuthorizationWireJson.Options);

    public RegistrationResponse DecodeResponse(JsonElement body) =>
        body.Deserialize<RegistrationResponse>(AuthorizationWireJson.Options)
     ?? throw new InvalidDataException("Invalid registration response.");

    private sealed record WireRegister(RegisterRequest Request, string? BearerToken);
}

internal sealed class RegisterReadQueryCodec : IRequestCodec<RegisterReadQuery, RegistrationResponse?>
{
    public JsonElement EncodeRequest(RegisterReadQuery request) =>
        JsonSerializer.SerializeToElement(new WireRead(request.ClientId, request.BearerToken), AuthorizationWireJson.Options);

    public RegisterReadQuery DecodeRequest(JsonElement body, ClaimsPrincipal? principal) {
        var wire = body.Deserialize<WireRead>(AuthorizationWireJson.Options)
                ?? throw new InvalidDataException("Invalid registration read query.");
        return new RegisterReadQuery(wire.ClientId, wire.BearerToken);
    }

    public JsonElement EncodeResponse(RegistrationResponse? response) =>
        JsonSerializer.SerializeToElement(response, AuthorizationWireJson.Options);

    public RegistrationResponse? DecodeResponse(JsonElement body) =>
        body.ValueKind == JsonValueKind.Null
            ? null
            : body.Deserialize<RegistrationResponse>(AuthorizationWireJson.Options)
           ?? throw new InvalidDataException("Invalid registration response.");

    private sealed record WireRead(string? ClientId, string? BearerToken);
}

internal sealed class RegisterReplaceQueryCodec : IRequestCodec<RegisterReplaceQuery, RegistrationResponse?>
{
    public JsonElement EncodeRequest(RegisterReplaceQuery request) =>
        JsonSerializer.SerializeToElement(
            new WireReplace(request.ClientId, request.Request, request.BearerToken),
            AuthorizationWireJson.Options);

    public RegisterReplaceQuery DecodeRequest(JsonElement body, ClaimsPrincipal? principal) {
        var wire = body.Deserialize<WireReplace>(AuthorizationWireJson.Options)
                ?? throw new InvalidDataException("Invalid registration replace query.");
        return new RegisterReplaceQuery(wire.ClientId, wire.Request, wire.BearerToken);
    }

    public JsonElement EncodeResponse(RegistrationResponse? response) =>
        JsonSerializer.SerializeToElement(response, AuthorizationWireJson.Options);

    public RegistrationResponse? DecodeResponse(JsonElement body) =>
        body.ValueKind == JsonValueKind.Null
            ? null
            : body.Deserialize<RegistrationResponse>(AuthorizationWireJson.Options)
           ?? throw new InvalidDataException("Invalid registration response.");

    private sealed record WireReplace(string? ClientId, RegisterRequest Request, string? BearerToken);
}

internal sealed class RegisterDeleteQueryCodec : IRequestCodec<RegisterDeleteQuery, bool>
{
    public JsonElement EncodeRequest(RegisterDeleteQuery request) =>
        JsonSerializer.SerializeToElement(new WireDelete(request.ClientId, request.BearerToken), AuthorizationWireJson.Options);

    public RegisterDeleteQuery DecodeRequest(JsonElement body, ClaimsPrincipal? principal) {
        var wire = body.Deserialize<WireDelete>(AuthorizationWireJson.Options)
                ?? throw new InvalidDataException("Invalid registration delete query.");
        return new RegisterDeleteQuery(wire.ClientId, wire.BearerToken);
    }

    public JsonElement EncodeResponse(bool response) =>
        JsonSerializer.SerializeToElement(response, AuthorizationWireJson.Options);

    public bool DecodeResponse(JsonElement body) =>
        body.ValueKind switch {
            JsonValueKind.True  => true,
            JsonValueKind.False => false,
            _                   => throw new InvalidDataException("Invalid registration delete response."),
        };

    private sealed record WireDelete(string? ClientId, string? BearerToken);
}
