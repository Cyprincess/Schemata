using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Schemata.Abstractions;
using Schemata.Dispatch;
using Schemata.Push.Http.Models;
using Schemata.Push.Skeleton;
using Schemata.Push.Skeleton.Control;
using Schemata.Push.Skeleton.Models;

namespace Schemata.Push.Http.Controllers;

[ApiController]
[Route("~" + PushConstants.Routes.Base)]
public sealed class PushController(IRequestDispatcher dispatcher, TimeProvider? time = null) : ControllerBase
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    [HttpPost(PushConstants.Routes.Subscriptions)]
    public async Task<IActionResult> Create([FromBody] CreatePushSubscriptionRequest request, CancellationToken ct) {
        var result = await dispatcher.SendAsync<CreatePushControlRequest, PushSubscriptionInfo?>(
            new(User, request.Provider, request.ProviderKey, request.Metadata, request.Registration), ct);
        return result is null ? NoContent() : StatusCode(StatusCodes.Status201Created, result);
    }

    [HttpGet(PushConstants.Routes.Subscriptions)]
    public async Task<IActionResult> List(
        [FromQuery] string? provider,
        [FromQuery(Name = "page_size")] int pageSize,
        [FromQuery(Name = "page_token")] string? pageToken,
        CancellationToken ct
    ) {
        var page = await dispatcher.SendAsync<ListPushControlRequest, PushSubscriptionPage<PushSubscriptionInfo>>(
            new(User, provider, pageSize, pageToken), ct);
        return Ok(new PushSubscriptionListResponse(page));
    }

    [HttpDelete(PushConstants.Routes.Subscriptions)]
    public async Task<IActionResult> Delete([FromBody] DeletePushSubscriptionRequest request, CancellationToken ct) {
        _ = await dispatcher.SendAsync<DeletePushControlRequest, Unit>(new(User, request.Subscription, request.BindingVersion, request.Timestamp), ct);
        return NoContent();
    }

    [HttpPost(PushConstants.Routes.Subscriptions + ":pause")]
    public Task<PushSubscriptionInfo> Pause([FromBody] PushSubscriptionChangeInput request, CancellationToken ct) =>
        ChangeSubscriptionAsync(SubscriptionChange.Pause, request, ct);

    [HttpPost(PushConstants.Routes.Subscriptions + ":resume")]
    public Task<PushSubscriptionInfo> Resume([FromBody] PushSubscriptionChangeInput request, CancellationToken ct) =>
        ChangeSubscriptionAsync(SubscriptionChange.Resume, request, ct);

    [HttpPost(PushConstants.Routes.Subscriptions + ":rotate")]
    public Task<PushSubscriptionInfo> Rotate([FromBody] PushSubscriptionChangeInput request, CancellationToken ct) =>
        ChangeSubscriptionAsync(SubscriptionChange.Rotate, request, ct);

    [HttpPost(PushConstants.Routes.Subscriptions + ":rebind")]
    public Task<PushSubscriptionInfo> Rebind([FromBody] PushSubscriptionChangeInput request, CancellationToken ct) =>
        ChangeSubscriptionAsync(SubscriptionChange.Rebind, request, ct);

    private Task<PushSubscriptionInfo> ChangeSubscriptionAsync(
        SubscriptionChange change, PushSubscriptionChangeInput request, CancellationToken ct
    ) => dispatcher.SendAsync<ChangePushSubscriptionControlRequest, PushSubscriptionInfo>(new(change, request) { Principal = User }, ct);

    [HttpPost(PushConstants.Routes.Subscriptions + ":joinChannel")]
    public Task<PushSubscriptionInfo> JoinChannel([FromBody] PushMembershipInput request, CancellationToken ct) =>
        ChangeMembershipAsync(MembershipChange.JoinChannel, request, ct);

    [HttpPost(PushConstants.Routes.Subscriptions + ":leaveChannel")]
    public Task<PushSubscriptionInfo> LeaveChannel([FromBody] PushMembershipInput request, CancellationToken ct) =>
        ChangeMembershipAsync(MembershipChange.LeaveChannel, request, ct);

    [HttpPost(PushConstants.Routes.Subscriptions + ":subscribeTopic")]
    public Task<PushSubscriptionInfo> SubscribeTopic([FromBody] PushMembershipInput request, CancellationToken ct) =>
        ChangeMembershipAsync(MembershipChange.SubscribeTopic, request, ct);

    [HttpPost(PushConstants.Routes.Subscriptions + ":unsubscribeTopic")]
    public Task<PushSubscriptionInfo> UnsubscribeTopic([FromBody] PushMembershipInput request, CancellationToken ct) =>
        ChangeMembershipAsync(MembershipChange.UnsubscribeTopic, request, ct);

    private Task<PushSubscriptionInfo> ChangeMembershipAsync(MembershipChange change, PushMembershipInput request, CancellationToken ct) =>
        dispatcher.SendAsync<ChangePushMembershipRequest, PushSubscriptionInfo>(
            new(request.Subscription, request.BindingVersion, request.Timestamp, change, request.Value) { Principal = User }, ct);

    [HttpPost(PushConstants.Routes.Subscriptions + ":send")]
    public async Task<IActionResult> Send([FromBody] SendPushWireRequest request, CancellationToken ct) {
        var result = await dispatcher.SendAsync<SendPushControlRequest, PushResult>(
            new(User, request, _time.GetUtcNow()), ct);
        return new ObjectResult(result) {
            DeclaredType = typeof(PushResult),
            StatusCode   = StatusCodes.Status200OK,
        };
    }
}
