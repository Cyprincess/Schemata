using System;
using System.Security.Claims;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions.Advisors;
using Schemata.Dispatch.Integration.Tests.Fixtures;
using Xunit;

namespace Schemata.Dispatch.Integration.Tests;

[Trait("Layer", "Integration")]
public class RequestContractsShould
{
    [Fact]
    public void Reject_A_Name_Registered_For_Different_Request_Types() {
        using var provider = new ServiceCollection().AddDispatch()
              .AddRequestContract<RenameWidget, string>("widgets")
              .AddRequestContract<CountWidgets, int>("widgets")
              .BuildServiceProvider();

        var error = Assert.Throws<InvalidOperationException>(() => provider.GetRequiredService<RequestContracts>());

        Assert.Contains("widgets", error.Message);
    }

    [Fact]
    public void Reject_A_Request_Type_Registered_Under_Different_Names() {
        using var provider = new ServiceCollection().AddDispatch()
              .AddRequestContract<RenameWidget, string>("widgets.rename")
              .AddRequestContract<RenameWidget, string>("widgets.rename-other")
              .BuildServiceProvider();

        var error = Assert.Throws<InvalidOperationException>(() => provider.GetRequiredService<RequestContracts>());

        Assert.Contains(nameof(RenameWidget), error.Message);
    }

    [Fact]
    public void Reject_Different_Responses_For_The_Same_Request_And_Name() {
        using var provider = new ServiceCollection().AddDispatch()
              .AddRequestContract<MultiResponseRequest, int>("widgets.count")
              .AddRequestContract<MultiResponseRequest, string>("widgets.count")
              .BuildServiceProvider();

        Assert.Throws<InvalidOperationException>(() => provider.GetRequiredService<RequestContracts>());
    }

    [Fact]
    public void Accept_Repeated_Identical_Registrations_And_Resolve_Them_In_Both_Directions() {
        using var provider = new ServiceCollection().AddDispatch()
              .AddRequestContract<RenameWidget, string>("widgets.rename")
              .AddRequestContract<CountWidgets, int>("widgets.count")
              .AddRequestContract<RenameWidget, string>("widgets.rename")
              .BuildServiceProvider();

        var contracts = provider.GetRequiredService<RequestContracts>();
        var rename = contracts.Require("widgets.rename");
        var count = contracts.Require("widgets.count");

        Assert.Equal(typeof(RenameWidget), rename.Request);
        Assert.Equal(typeof(string), rename.Response);
        Assert.Same(rename, contracts.Require(typeof(RenameWidget), typeof(string)));
        Assert.Same(count, contracts.Require(typeof(CountWidgets), typeof(int)));
        Assert.Equal(2, contracts.All.Length);
        Assert.Contains(rename, contracts.All);
        Assert.Contains(count, contracts.All);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" 	")]
    public void Reject_An_Empty_Or_Whitespace_Contract_Name(string name) {
        using var provider = new ServiceCollection().AddDispatch()
              .AddRequestContract<RenameWidget, string>(name)
              .BuildServiceProvider();

        Assert.Throws<InvalidOperationException>(() => provider.GetRequiredService<RequestContracts>());
    }

    [Fact]
    public void Reject_An_Unknown_Name_And_Unregistered_Request_Type() {
        using var provider = new ServiceCollection().AddDispatch()
              .AddRequestContract<RenameWidget, string>("widgets.rename")
              .BuildServiceProvider();
        var contracts = provider.GetRequiredService<RequestContracts>();

        Assert.Throws<InvalidOperationException>(() => contracts.Require("Widgets.rename"));
        Assert.Throws<InvalidOperationException>(() => contracts.Require(typeof(CountWidgets), typeof(int)));
    }

    [Fact]
    public void Reject_A_Response_Type_That_Does_Not_Match_The_Contract() {
        using var provider = new ServiceCollection().AddDispatch()
              .AddRequestContract<RenameWidget, string>("widgets.rename")
              .BuildServiceProvider();
        var contracts = provider.GetRequiredService<RequestContracts>();

        Assert.Throws<InvalidOperationException>(() => contracts.Require(typeof(RenameWidget), typeof(int)));
    }

    [Fact]
    public async Task Invoke_A_Runtime_Registered_Contract_Through_The_Scoped_Executor() {
        var services = new ServiceCollection().AddDispatch()
              .AddRequestContract(typeof(RenameWidget), typeof(string), "widgets.rename")
              .AddRequestContract<RenameWidget, string>("widgets.rename");
        services.AddScoped<IRequestHandler<RenameWidget, string>, RenameHandler>();
        using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        using var first = provider.CreateScope();
        using var second = provider.CreateScope();
        var contract = Assert.Single(provider.GetRequiredService<RequestContracts>().All);
        using var source = new CancellationTokenSource();

        var firstResult = await contract.InvokeAsync(new RenameWidget("hub"), first.ServiceProvider, source.Token);
        var secondResult = await contract.InvokeAsync(new RenameWidget("rim"), first.ServiceProvider, source.Token);
        var thirdResult = await contract.InvokeAsync(new RenameWidget("spoke"), second.ServiceProvider, source.Token);

        Assert.Equal("hub:1", firstResult);
        Assert.Equal("rim:2", secondResult);
        Assert.Equal("spoke:1", thirdResult);
    }

    [Fact]
    public async Task Round_Trip_With_A_Custom_Closed_Codec_Without_Any_Provider_And_Keep_Local_Dispatch_Codec_Free() {
        var services = new ServiceCollection()
                       .AddDispatch()
                       .AddRequestContract<AuthorizedRename, string>("widgets.authorized-rename")
                       .AddScoped<IRequestCodec<AuthorizedRename, string>, AuthorizedRenameCodec>()
                       .AddScoped<IRequestHandler<RenameWidget, string>, RenameHandler>();
        using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        using var scope    = provider.CreateScope();

        var contracts = provider.GetRequiredService<RequestContracts>();
        var contract  = contracts.Require(typeof(AuthorizedRename), typeof(string));
        var caller    = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "alice")], "Bearer"));

        var encodedRequest = contract.EncodeRequest(new AuthorizedRename("hub") { Principal = caller }, scope.ServiceProvider);
        Assert.False(encodedRequest.TryGetProperty("principal", out _));
        Assert.Equal("hub", encodedRequest.GetProperty("label").GetString());

        var decodedRequest = Assert.IsType<AuthorizedRename>(
            contract.DecodeRequest(encodedRequest, caller, scope.ServiceProvider));
        Assert.Equal("hub", decodedRequest.Name);
        Assert.Same(caller, decodedRequest.Principal);

        var encodedResponse = contract.EncodeResponse("renamed:hub", scope.ServiceProvider);
        Assert.Equal("renamed:hub", Assert.IsType<string>(contract.DecodeResponse(encodedResponse, scope.ServiceProvider)));

        // Ordinary local dispatch without any codec still works with only AddDispatch().
        var dispatcher = scope.ServiceProvider.GetRequiredService<IRequestDispatcher>();
        Assert.Equal("local:1", await dispatcher.SendAsync<RenameWidget, string>(new RenameWidget("local")));
    }

    private sealed record MultiResponseRequest : IRequest<int>, IRequest<string>;

    private sealed record AuthorizedRename(string Name) : IRequest<string>, IRequestPrincipal
    {
        public ClaimsPrincipal? Principal { get; set; }
    }

    private sealed class AuthorizedRenameCodec : IRequestCodec<AuthorizedRename, string>
    {
        public JsonElement EncodeRequest(AuthorizedRename request) =>
            JsonSerializer.SerializeToElement(new { label = request.Name });

        public AuthorizedRename DecodeRequest(JsonElement body, ClaimsPrincipal? principal) =>
            new(body.GetProperty("label").GetString()!) { Principal = principal };

        public JsonElement EncodeResponse(string response) =>
            JsonSerializer.SerializeToElement(new { result = response });

        public string DecodeResponse(JsonElement body) =>
            body.GetProperty("result").GetString()!;
    }

    private sealed class RenameHandler : IRequestHandler<RenameWidget, string>
    {
        private int _calls;

        public Task<string> HandleAsync(RenameWidget request, AdviceContext context, CancellationToken ct = default) =>
            Task.FromResult($"{request.Name}:{++_calls}");
    }
}
