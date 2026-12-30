using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace Schemata.Insight.Foundation.Tests;

internal static class ContinuationProtection
{
    internal static void Register(IServiceCollection services) {
        var protector = new Mock<IDataProtector>(MockBehavior.Strict);
        protector.Setup(static value => value.CreateProtector(It.IsAny<string>())).Returns(protector.Object);
        protector.Setup(static value => value.Protect(It.IsAny<byte[]>())).Returns(static (byte[] bytes) => bytes);
        protector.Setup(static value => value.Unprotect(It.IsAny<byte[]>())).Returns(static (byte[] bytes) => bytes);
        services.AddOptions();
        services.AddSingleton<IDataProtectionProvider>(protector.Object);
    }
}
