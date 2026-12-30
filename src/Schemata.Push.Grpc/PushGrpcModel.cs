using System;
using Grpc.Core;
using ProtoBuf;
using ProtoBuf.Meta;
using Schemata.Transport.Grpc;

namespace Schemata.Push.Grpc;

/// <summary>
///     The host's protobuf model for Push control-plane marshalling and server reflection.
/// </summary>
public sealed class PushGrpcModel
{
    /// <summary>The fully-qualified gRPC service name.</summary>
    public const string ServiceName = "schemata.push.v1.PushControl";

    private static readonly Type[] ContractTypes = [
        typeof(PushSubscriptionView),
        typeof(CreatePushSubscriptionCommand),
        typeof(PushSubscriptionRegistrationMessage),
        typeof(ListPushSubscriptionsQuery),
        typeof(ListPushSubscriptionsResult),
        typeof(DeletePushSubscriptionCommand),
        typeof(DeletePushSubscriptionResult),
        typeof(ChangePushSubscriptionCommand),
        typeof(ChangePushMembershipCommand),
        typeof(PushContentMessage),
        typeof(PushEndpointMessage),
        typeof(SubscriptionRefMessage),
        typeof(PushParameter),
        typeof(PushTargetMessage),
        typeof(SendPushCommand),
        typeof(PushOperationStatusMessage),
        typeof(PushOperationResponseMessage),
        typeof(PushOperationMetadataMessage),
        typeof(PushOperationMessage),
        typeof(TransportOutcome),
        typeof(PushReportMessage),
        typeof(SendPushResult),
    ];

    /// <summary>Initializes the model and registers every contract type.</summary>
    public PushGrpcModel() {
        Model = RuntimeTypeModel.Create();
        Model.DefaultCompatibilityLevel = CompatibilityLevel.Level300;
        Model.Add(typeof(SendPushOptionsSurrogate), true);
        Model.SetSurrogate<SendPushOptions?, SendPushOptionsSurrogate?>(
            SendPushOptionsSurrogate.FromOptions, SendPushOptionsSurrogate.ToOptions);
        foreach (var type in ContractTypes) {
            Model.Add(type, true);
        }

        Create = Unary<CreatePushSubscriptionCommand, PushSubscriptionView>("Create");
        List   = Unary<ListPushSubscriptionsQuery, ListPushSubscriptionsResult>("List");
        Delete = Unary<DeletePushSubscriptionCommand, DeletePushSubscriptionResult>("Delete");
        Pause = Unary<ChangePushSubscriptionCommand, PushSubscriptionView>("Pause");
        Resume = Unary<ChangePushSubscriptionCommand, PushSubscriptionView>("Resume");
        Rotate = Unary<ChangePushSubscriptionCommand, PushSubscriptionView>("Rotate");
        Rebind = Unary<ChangePushSubscriptionCommand, PushSubscriptionView>("Rebind");
        JoinChannel = Unary<ChangePushMembershipCommand, PushSubscriptionView>("JoinChannel");
        LeaveChannel = Unary<ChangePushMembershipCommand, PushSubscriptionView>("LeaveChannel");
        SubscribeTopic = Unary<ChangePushMembershipCommand, PushSubscriptionView>("SubscribeTopic");
        UnsubscribeTopic = Unary<ChangePushMembershipCommand, PushSubscriptionView>("UnsubscribeTopic");
        Send   = Unary<SendPushCommand, SendPushResult>("Send");
    }

    public Method<CreatePushSubscriptionCommand, PushSubscriptionView> Create { get; }
    public Method<ListPushSubscriptionsQuery, ListPushSubscriptionsResult> List { get; }
    public Method<DeletePushSubscriptionCommand, DeletePushSubscriptionResult> Delete { get; }
    public Method<ChangePushSubscriptionCommand, PushSubscriptionView> Pause { get; }
    public Method<ChangePushSubscriptionCommand, PushSubscriptionView> Resume { get; }
    public Method<ChangePushSubscriptionCommand, PushSubscriptionView> Rotate { get; }
    public Method<ChangePushSubscriptionCommand, PushSubscriptionView> Rebind { get; }
    public Method<ChangePushMembershipCommand, PushSubscriptionView> JoinChannel { get; }
    public Method<ChangePushMembershipCommand, PushSubscriptionView> LeaveChannel { get; }
    public Method<ChangePushMembershipCommand, PushSubscriptionView> SubscribeTopic { get; }
    public Method<ChangePushMembershipCommand, PushSubscriptionView> UnsubscribeTopic { get; }
    public Method<SendPushCommand, SendPushResult> Send { get; }

    private Method<TRequest, TResponse> Unary<TRequest, TResponse>(string name) =>
        new(MethodType.Unary, ServiceName, name, Marshaller<TRequest>(), Marshaller<TResponse>());

    /// <summary>The protobuf runtime model backing the control-plane marshallers.</summary>
    public RuntimeTypeModel Model { get; }

    /// <summary>Creates a marshaller for a contract type from the shared model.</summary>
    public Marshaller<T> Marshaller<T>() => GrpcMarshallers.Create<T>(Model);
}
