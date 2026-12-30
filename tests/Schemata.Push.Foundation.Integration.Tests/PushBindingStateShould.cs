using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions.Errors;
using Schemata.Abstractions.Exceptions;
using Schemata.Push.Skeleton;
using Schemata.Push.Skeleton.Models;
using Schemata.Push.Tests.Fixtures;
using Xunit;

namespace Schemata.Push.Foundation.Integration.Tests;

[Trait("Layer", "Integration")]
public sealed class PushBindingStateShould
{
    [Fact]
    public async Task Reject_A_Managed_Registration_With_An_Empty_Address_Before_Invoking_The_Provider() {
        const string provider = "example";
        var validator = new Moq.Mock<IPushRegistrationValidator>(Moq.MockBehavior.Strict);
        await using var host = await ManagedPushHost.StartAsync(schema => schema.UsePush(), services =>
            services.AddKeyedSingleton(provider, validator.Object));

        var error = await Assert.ThrowsAsync<InvalidArgumentException>(() => host.EnrollAsync(provider, "stable", ""));

        var detail = Assert.IsType<ErrorInfoDetail>(Assert.Single(error.Details!));
        Assert.Equal("registration.binding", detail.Metadata!["field"]);
        validator.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Compare_And_Write_Permission_And_Pause_Across_Independent_Repository_Scopes() {
        const string provider = "example";
        await using var host = await ManagedPushHost.StartAsync(schema => schema.UsePush(), services =>
            services.AddKeyedSingleton<IPushRegistrationValidator>(provider, Moq.Mock.Of<IPushRegistrationValidator>()),
            independentConnections: true);
        var endpoint = await host.EnrollAsync(provider, "stable", "https://receiver.example.test/hook");
        await using var a = host.Services.CreateAsyncScope();
        await using var b = host.Services.CreateAsyncScope();
        var first = a.ServiceProvider.GetRequiredService<ISubscriptionTargets>();
        var second = b.ServiceProvider.GetRequiredService<ISubscriptionTargets>();
        var storeA = a.ServiceProvider.GetRequiredService<PushBindingStateStore>();
        var storeB = b.ServiceProvider.GetRequiredService<PushBindingStateStore>();
        var left = Assert.IsAssignableFrom<Schemata.Push.Skeleton.Entities.SchemataPushSubscription>(await first.FindAsync(endpoint));
        var right = Assert.IsAssignableFrom<Schemata.Push.Skeleton.Entities.SchemataPushSubscription>(await second.FindAsync(endpoint));
        var pause = DateTimeOffset.UnixEpoch.AddMinutes(10);
        var oldStamp = right.Timestamp;
        var permission = new PushBindingState(PushBindingPermission.Granted, Guid.NewGuid(), NotBefore: pause);
        Assert.True(await storeA.WriteAsync(left, permission, default));
        Assert.False(await storeB.WriteAsync(right, permission with { Permission = PushBindingPermission.Paused, NotBefore = pause.AddMinutes(-9) }, default));
        var current = Assert.IsAssignableFrom<Schemata.Push.Skeleton.Entities.SchemataPushSubscription>(await second.FindAsync(endpoint));
        Assert.Equal(endpoint.Version, current.BindingVersion);
        Assert.NotEqual(oldStamp, current.Timestamp);
        Assert.Equal(permission, storeB.Read(current));
    }
}
