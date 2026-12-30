namespace Schemata.Push.Skeleton.Control;

public static class PushPolicies
{
    public const string Create = "push.subscriptions.create";
    public const string List = "push.subscriptions.get";
    public const string Delete = "push.subscriptions.delete";
    public const string Pause = "push.subscriptions.pause";
    public const string Resume = "push.subscriptions.resume";
    public const string Rotate = "push.subscriptions.rotate";
    public const string Rebind = "push.subscriptions.rebind";
    public const string JoinChannel = "push.subscriptions.joinChannel";
    public const string LeaveChannel = "push.subscriptions.leaveChannel";
    public const string SubscribeTopic = "push.subscriptions.subscribeTopic";
    public const string UnsubscribeTopic = "push.subscriptions.unsubscribeTopic";
    public const string Send = "push.send";
}
