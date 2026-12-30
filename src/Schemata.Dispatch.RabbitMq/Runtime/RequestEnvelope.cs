using System;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Schemata.Dispatch.RabbitMq.Runtime;

/// <summary>Protected internal envelope for a unary request sent over RabbitMQ.</summary>
internal sealed record RequestEnvelope(
    string           Contract,
    string           CorrelationId,
    DateTimeOffset   Deadline,
    MessageContext?  Context,
    RequestIdentity? Caller,
    JsonElement      Body
);

/// <summary>Explicit wrapper distinguishing a successful JSON null response from an absent reply body.</summary>
internal sealed record ReplyValue(
    [property: JsonRequired] JsonElement Value
);

/// <summary>Protected internal envelope for a unary reply returned over RabbitMQ Direct Reply-To.</summary>
internal sealed record ReplyEnvelope(
    string          Contract,
    string          CorrelationId,
    DateTimeOffset  Deadline,
    ReplyValue?     Body,
    RequestFailure? Error
);
