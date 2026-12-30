using Schemata.Authorization.Skeleton.Contexts;
using Schemata.Authorization.Skeleton.Entities;
using Schemata.Authorization.Skeleton.Exceptions;
using Xunit;
using static Schemata.Authorization.Skeleton.AuthorizationConstants;

namespace Schemata.Authorization.Skeleton.Tests;

public class AuthorizationCallbackExtensionsShould
{
    private const string Callback = "https://client.example/callback";
    private const string State = "validated-state";
    private const string SessionState = "validated-session-state";

    [Theory]
    [InlineData(OAuthErrors.AccessDenied, ResponseModes.Query)]
    [InlineData(OAuthErrors.UnauthorizedClient, ResponseModes.Fragment)]
    [InlineData(OAuthErrors.UnsupportedResponseType, ResponseModes.Fragment)]
    public void Project_Validated_Facts_Over_The_Current_Request_And_Error(string status, string mode) {
        var context = new AuthorizeContext<SchemataApplication> {
            RedirectUri = Callback, State = State, ResponseMode = mode, SessionState = SessionState,
            Request = new() {
                RedirectUri = "https://elsewhere.example/request", State = "request-state", ResponseMode = ResponseModes.FormPost,
            },
        };

        var error = Prefilled(status).WithCallback(context);

        Assert.Equal(status, error.Status);
        Assert.Equal(Callback, error.RedirectUri);
        Assert.Equal(State, error.State);
        Assert.Equal(mode, error.ResponseMode);
        Assert.Equal(SessionState, error.SessionState);
        Assert.False(error.OmitErrorParameters);
    }

    [Theory]
    [InlineData(Callback, ResponseModes.Query, true)]
    [InlineData(Callback, null, false)]
    [InlineData(null, ResponseModes.Query, false)]
    public void Clear_Stale_Callback_And_Session_State_For_A_Local_Error(string? redirect, string? mode, bool omit) {
        var context = new AuthorizeContext<SchemataApplication> {
            RedirectUri = redirect, State = State, ResponseMode = mode, SessionState = SessionState,
        };
        var prefilled = Prefilled(OAuthErrors.InvalidRequest);
        prefilled.OmitErrorParameters = omit;

        var error = prefilled.WithCallback(context);

        Assert.Equal(OAuthErrors.InvalidRequest, error.Status);
        Assert.Equal(omit, error.OmitErrorParameters);
        Assert.Null(error.RedirectUri);
        Assert.Null(error.State);
        Assert.Null(error.ResponseMode);
        Assert.Null(error.SessionState);
    }

    private static OAuthException Prefilled(string status) => new(status, "rejected") {
        RedirectUri = "https://elsewhere.example/error", State = "error-state", ResponseMode = ResponseModes.FormPost,
    };
}
