using System.Threading;
using System.Threading.Tasks;
using Moq;
using Schemata.Authorization.Foundation.Services;
using Schemata.Security.Skeleton.Entities;
using Schemata.Security.Skeleton.Services;
using Xunit;

namespace Schemata.Authorization.Foundation.Tests;

public sealed class LogoutSessionParticipantsShould
{
    [Fact]
    public async Task Discover_Logout_Participants_Only_From_Participation_Facts() {
        var tokens = new Mock<ITokenStore<SchemataToken>>();
        tokens.Setup(value => value.ListParticipantsAsync("users/user-1", "sid-1", It.IsAny<CancellationToken>()))
              .ReturnsAsync(["applications/expired-client"]);

        var clients = await LogoutSessionHelper.GetSessionClientsAsync(
            tokens.Object, "users/user-1", "sid-1", CancellationToken.None);

        Assert.Equal("applications/expired-client", Assert.Single(clients));
        tokens.Verify(value => value.ListBySessionAsync(
                          It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);
        tokens.Verify(value => value.ListByParentAsync(
                          It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);
    }
}
