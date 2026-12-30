using Microsoft.AspNetCore.Builder;
using Schemata.Tests.AuthorizationScim;

await AuthorizationScimTestHost.RunAsync(WebApplication.CreateBuilder(args));

namespace Schemata.Authorization.Scim.Integration.Tests
{
    public sealed class Program;
}
