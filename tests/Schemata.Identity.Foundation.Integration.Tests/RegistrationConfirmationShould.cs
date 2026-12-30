using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Schemata.Abstractions.Advisors;
using Schemata.Identity.Foundation.Services;
using Schemata.Identity.Foundation.Integration.Tests.Fixtures;
using Schemata.Identity.Skeleton.Advisors;
using Schemata.Identity.Skeleton.Entities;
using Schemata.Identity.Skeleton.Managers;
using Schemata.Identity.Skeleton.Models;
using Schemata.Identity.Skeleton.Services;
using Xunit;

namespace Schemata.Identity.Foundation.Integration.Tests;

[Trait("Layer", "Integration")]
public sealed class RegistrationConfirmationShould
{
    private const string Username = "confirmation-user";
    private const string Password = "Valid-Pass123!";
    private const string OriginalEmail = "original@example.com";
    private const string AdvisedEmail = "advised@example.com";
    private const string OriginalPhone = "+12025550123";
    private const string AdvisedPhone = "+442071234567";

    private static readonly JsonSerializerOptions Wire = new(JsonSerializerDefaults.Web) {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
    };

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task Only_The_Required_Unconfirmed_Contact_Receives_A_Redeemable_Code(bool email, bool phoneAlreadyConfirmed) {
        var delivery = new ConfirmationDelivery();
        using var factory = Factory(delivery, email, !email || phoneAlreadyConfirmed, user => {
            if (email) {
                user.Email = AdvisedEmail;
            } else {
                user.PhoneNumber = AdvisedPhone;
            }

            user.PhoneNumberConfirmed = phoneAlreadyConfirmed;
        });
        using var client = factory.CreateClient();
        await RegisterAsync(client, new() { Username = Username, EmailAddress = OriginalEmail, PhoneNumber = OriginalPhone, Password = Password });

        await AssertLoginAsync(client, HttpStatusCode.Unauthorized, username: Username);
        if (email) {
            var code = Assert.Single(delivery.Email);
            Assert.Equal(AdvisedEmail, code.Destination);
            Assert.Empty(delivery.Sms);
            await RedeemAsync(client, nameof(ConfirmRequest.EmailAddress), code);
        } else {
            var code = Assert.Single(delivery.Sms);
            Assert.Equal(AdvisedPhone, code.Destination);
            Assert.Empty(delivery.Email);
            await RedeemAsync(client, nameof(ConfirmRequest.PhoneNumber), code);
        }

        var stored = await FindByNameAsync(factory, Username);
        Assert.Equal(Username, stored.UserName);
        Assert.Equal(email ? AdvisedEmail : OriginalEmail, stored.Email);
        Assert.Equal(email ? "12025550123" : "442071234567", stored.PhoneNumber);
        Assert.Equal(email, stored.EmailConfirmed);
        Assert.Equal(!email || phoneAlreadyConfirmed, stored.PhoneNumberConfirmed);
        await AssertLoginAsync(client, HttpStatusCode.OK, username: Username);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task Both_Advised_Contacts_Can_Redeem_The_Original_Codes_Before_Login(bool supplied, bool phoneFirst) {
        var delivery = new ConfirmationDelivery();
        using var factory = Factory(delivery, true, true, static user => {
            user.Email = AdvisedEmail;
            user.PhoneNumber = AdvisedPhone;
        });
        using var client = factory.CreateClient();
        await RegisterAsync(client, new() {
            Username = Username, EmailAddress = supplied ? OriginalEmail : null,
            PhoneNumber = supplied ? OriginalPhone : null, Password = Password,
        });

        var email = Assert.Single(delivery.Email);
        var phone = Assert.Single(delivery.Sms);
        Assert.Equal(AdvisedEmail, email.Destination);
        Assert.Equal(AdvisedPhone, phone.Destination);
        await AssertLoginAsync(client, HttpStatusCode.Unauthorized, username: Username);

        await RedeemAsync(client, phoneFirst ? nameof(ConfirmRequest.PhoneNumber) : nameof(ConfirmRequest.EmailAddress), phoneFirst ? phone : email);
        var partial = await FindByNameAsync(factory, Username);
        Assert.Equal(!phoneFirst, partial.EmailConfirmed);
        Assert.Equal(phoneFirst, partial.PhoneNumberConfirmed);
        await AssertLoginAsync(client, HttpStatusCode.Unauthorized, username: Username);

        await RedeemAsync(client, phoneFirst ? nameof(ConfirmRequest.EmailAddress) : nameof(ConfirmRequest.PhoneNumber), phoneFirst ? email : phone);
        var confirmed = await FindByNameAsync(factory, Username);
        Assert.True(confirmed.EmailConfirmed);
        Assert.True(confirmed.PhoneNumberConfirmed);
        await AssertLoginAsync(client, HttpStatusCode.OK, username: Username);
    }

    [Fact]
    public async Task Unchanged_Split_Phone_Receives_The_Complete_Number_And_Can_Be_Confirmed() {
        var delivery = new ConfirmationDelivery();
        using var factory = Factory(delivery, false, true);
        using var client = factory.CreateClient();
        await RegisterAsync(client, new() { Username = Username, PhoneRegion = "+1", PhoneNumber = "2025550123", Password = Password });

        var code = Assert.Single(delivery.Sms);
        Assert.Equal(OriginalPhone, code.Destination);
        await RedeemAsync(client, nameof(ConfirmRequest.PhoneNumber), code);

        var stored = await FindByNameAsync(factory, Username);
        Assert.Equal("12025550123", stored.PhoneNumber);
        Assert.True(stored.PhoneNumberConfirmed);
        await AssertLoginAsync(client, HttpStatusCode.OK, username: Username);
    }

    [Fact]
    public async Task Phone_Alias_Delivers_To_The_Advised_Number_Not_The_Custom_Lookup_Key() {
        const string comparisonKey = "442079876543";
        var delivery = new ConfirmationDelivery();
        using var factory = Factory(delivery, false, true, static user => user.PhoneNumber = AdvisedPhone).WithServices(services => {
            services.Replace(ServiceDescriptor.Scoped<IUserAliasResolver, EnabledUserAliasResolver>());
            services.Replace(ServiceDescriptor.Singleton<IPhoneNumberNormalizer>(new AdvisedPhoneNormalizer(comparisonKey)));
        });
        using var client = factory.CreateClient();
        await RegisterAsync(client, new() { PhoneNumber = OriginalPhone, Password = Password });

        var code = Assert.Single(delivery.Sms);
        Assert.Equal(AdvisedPhone, code.Destination);
        await RedeemAsync(client, nameof(ConfirmRequest.PhoneNumber), code);

        var stored = await FindByNameAsync(factory, comparisonKey);
        Assert.Equal(comparisonKey, stored.UserName);
        Assert.Equal(comparisonKey, stored.PhoneNumber);
        Assert.True(stored.PhoneNumberConfirmed);
        await AssertLoginAsync(client, HttpStatusCode.OK, phone: AdvisedPhone);
    }

    [Fact]
    public async Task New_Phone_Can_Be_Confirmed_Only_On_The_Authenticated_Account() {
        var delivery = new ConfirmationDelivery();
        using var factory = Factory(delivery, false, false);
        using var owner = factory.CreateClient();
        using var anonymous = factory.CreateClient();
        using var registered = await owner.PostAsJsonAsync("/Authenticate/Register", new RegisterRequest {
            Username = Username, PhoneNumber = OriginalPhone, Password = Password, UseCookies = true,
        }, Wire);
        Assert.Equal(HttpStatusCode.OK, registered.StatusCode);

        using var change = await owner.PutAsJsonAsync("/Account/Profile/Phone", new ProfileRequest { PhoneNumber = AdvisedPhone }, Wire);
        Assert.Equal(HttpStatusCode.Accepted, change.StatusCode);
        var code = Assert.Single(delivery.Sms);
        Assert.Equal(AdvisedPhone, code.Destination);
        await RedeemAsync(anonymous, nameof(ConfirmRequest.PhoneNumber), code);
        var pending = await FindByNameAsync(factory, Username);
        Assert.Equal("12025550123", pending.PhoneNumber);
        Assert.False(pending.PhoneNumberConfirmed);

        await RedeemAsync(owner, nameof(ConfirmRequest.PhoneNumber), code);
        var changed = await FindByNameAsync(factory, Username);
        Assert.Equal("442071234567", changed.PhoneNumber);
        Assert.True(changed.PhoneNumberConfirmed);
    }

    private static WebAppFactory Factory(ConfirmationDelivery delivery, bool email, bool phone, Action<SchemataUser>? advise = null) {
        return new WebAppFactory().WithServices(services => {
            services.Configure<IdentityOptions>(options => {
                options.SignIn.RequireConfirmedEmail = email;
                options.SignIn.RequireConfirmedPhoneNumber = phone;
            });
            services.AddSingleton<IMailSender<SchemataUser>>(delivery);
            services.AddSingleton<IMessageSender<SchemataUser>>(delivery);
            if (advise is not null) {
                services.AddSingleton<IIdentityRegisterUserAdvisor>(new RegistrationAdvisor(advise));
            }
        });
    }

    private static async Task RegisterAsync(HttpClient client, RegisterRequest request) {
        using var response = await client.PostAsJsonAsync("/Authenticate/Register", request, Wire);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.DoesNotContain("access_token", await response.Content.ReadAsStringAsync());
    }

    private static async Task AssertLoginAsync(HttpClient client, HttpStatusCode status, string? username = null, string? phone = null) {
        using var response = await client.PostAsJsonAsync("/Authenticate/Login", new LoginRequest {
            Username = username, PhoneNumber = phone, Password = Password,
        }, Wire);
        Assert.Equal(status, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        if (status == HttpStatusCode.OK) {
            using var json = JsonDocument.Parse(body);
            Assert.False(string.IsNullOrEmpty(json.RootElement.GetProperty("access_token").GetString()));
        } else {
            Assert.DoesNotContain("access_token", body);
        }
    }

    private static async Task RedeemAsync(HttpClient client, string field, Delivery code) {
        using var response = await client.GetAsync(
            $"/Authenticate/Confirm?{field}={Uri.EscapeDataString(code.Destination)}&code={Uri.EscapeDataString(code.Code)}");
        Assert.True(response.StatusCode == HttpStatusCode.NoContent,
            $"Confirmation returned {response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
    }

    private static async Task<SchemataUser> FindByNameAsync(WebAppFactory factory, string name) {
        using var scope = factory.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<SchemataUserManager<SchemataUser>>();
        return Assert.IsType<SchemataUser>(await users.FindByNameAsync(name));
    }

    private sealed class RegistrationAdvisor(Action<SchemataUser> advise) : IIdentityRegisterUserAdvisor
    {
        public int Order => 0;

        public Task<AdviseResult> AdviseAsync(AdviceContext context, SchemataUser user, RegisterRequest request,
            IHandledResponse<Schemata.Identity.Skeleton.IdentityResult<ClaimsPrincipal>> handled, CancellationToken ct = default) {
            advise(user);
            return Task.FromResult(AdviseResult.Continue);
        }
    }

    private sealed class AdvisedPhoneNormalizer(string comparisonKey) : IPhoneNumberNormalizer
    {
        public string NormalizePhoneNumber(string fullE164) =>
            fullE164 == AdvisedPhone ? comparisonKey : throw new FormatException();
    }

    private sealed record Delivery(string Destination, string Code);

    private sealed class ConfirmationDelivery : IMailSender<SchemataUser>, IMessageSender<SchemataUser>
    {
        public List<Delivery> Email { get; } = [];
        public List<Delivery> Sms { get; } = [];

        Task IMailSender<SchemataUser>.SendConfirmationCodeAsync(SchemataUser user, string email, string code) {
            Email.Add(new(email, code));
            return Task.CompletedTask;
        }

        Task IMessageSender<SchemataUser>.SendConfirmationCodeAsync(SchemataUser user, string phone, string code) {
            Sms.Add(new(phone, code));
            return Task.CompletedTask;
        }

        public Task SendPasswordResetCodeAsync(SchemataUser user, string destination, string code) => throw new NotSupportedException();
    }
}
