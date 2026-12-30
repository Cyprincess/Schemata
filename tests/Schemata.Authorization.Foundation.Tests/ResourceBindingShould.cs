using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.Extensions.Primitives;
using Moq;
using Schemata.Authorization.Skeleton.Exceptions;
using Schemata.Authorization.Foundation.Binding;
using Schemata.Authorization.Skeleton.Models;
using Xunit;
using static Schemata.Authorization.Skeleton.AuthorizationConstants;

namespace Schemata.Authorization.Foundation.Tests;

public class ResourceBindingShould
{
    [Fact]
    public async Task Bind_Repeated_Resource_Parameters_From_The_Query_As_A_Collection() {
        var request = await BindQueryAsync(new(new Dictionary<string, StringValues> {
            [Parameters.Resource] = new(["https://cal.example.com/", "https://contacts.example.com/"]),
        }));

        Assert.Equal(
            new[] { "https://cal.example.com/", "https://contacts.example.com/" },
            request.Resource);
    }

    [Fact]
    public async Task Bind_Repeated_Resource_Parameters_From_The_Form_As_A_Collection() {
        var request = await BindFormAsync(new(new() {
            [Parameters.Resource] = new(["https://cal.example.com/", "https://contacts.example.com/"]),
        }));

        Assert.Equal(
            new[] { "https://cal.example.com/", "https://contacts.example.com/" },
            request.Resource);
    }

    [Fact]
    public async Task Bind_A_Single_Resource_Parameter_As_A_One_Element_Collection() {
        var request = await BindQueryAsync(new(new Dictionary<string, StringValues> {
            [Parameters.Resource] = "https://api.example.com/",
        }));

        Assert.Equal(new[] { "https://api.example.com/" }, request.Resource);
    }

    [Fact]
    public async Task Leave_Resource_Unset_When_The_Parameter_Is_Absent() {
        var request = await BindQueryAsync(new(new Dictionary<string, StringValues> {
            [Parameters.ResponseType] = "code",
        }));

        Assert.Null(request.Resource);
    }

    [Fact]
    public async Task Skip_Empty_Entries_When_Collecting_Repeated_Resource_Parameters() {
        var request = await BindQueryAsync(new(new Dictionary<string, StringValues> {
            [Parameters.Resource] = new(["", "https://cal.example.com/"]),
        }));

        Assert.Equal(new[] { "https://cal.example.com/" }, request.Resource);
    }

    [Fact]
    public async Task Bind_Single_Client_Id_Despite_Repeated_Unmapped_Parameters() {
        var request = await BindQueryAsync(new(new Dictionary<string, StringValues> {
            [Parameters.ClientId] = "client-1",
            ["custom"] = new(["a", "b"]),
        }));

        Assert.Equal("client-1", request.ClientId);
    }

    [Theory]
    [InlineData(Parameters.ClientId)]
    [InlineData(Parameters.Scope)]
    public async Task Reject_Repeated_Scalar_Parameters_In_The_Query(string parameter) {
        var ex = await Assert.ThrowsAsync<OAuthException>(() => BindQueryAsync(
            new(new Dictionary<string, StringValues> { [parameter] = new(["first", "second"]) })));

        Assert.Equal(OAuthErrors.InvalidRequest, ex.Status);
    }

    [Fact]
    public async Task Reject_Repeated_Client_Id_In_The_Form() {
        var ex = await Assert.ThrowsAsync<OAuthException>(() => BindFormAsync(
            new(new() { [Parameters.ClientId] = new(["client-1", "client-2"]) })));

        Assert.Equal(OAuthErrors.InvalidRequest, ex.Status);
    }

    private static async Task<AuthorizeRequest> BindQueryAsync(QueryCollection query) {
        var context = new DefaultHttpContext { Request = { Query = query } };

        var binding = new Mock<ModelBindingContext>();
        binding.SetupGet(b => b.HttpContext).Returns(context);
        binding.SetupProperty(b => b.Result);

        await new OAuthQueryBinder<AuthorizeRequest>().BindModelAsync(binding.Object);

        return Assert.IsType<AuthorizeRequest>(binding.Object.Result.Model);
    }

    private static async Task<TokenRequest> BindFormAsync(FormCollection form) {
        var context = new DefaultHttpContext { Request = {
                ContentType = "application/x-www-form-urlencoded", Form = form,
            },
        };

        var binding = new Mock<ModelBindingContext>();
        binding.SetupGet(b => b.HttpContext).Returns(context);
        binding.SetupProperty(b => b.Result);

        await new OAuthFormBinder<TokenRequest>().BindModelAsync(binding.Object);

        return Assert.IsType<TokenRequest>(binding.Object.Result.Model);
    }
}
