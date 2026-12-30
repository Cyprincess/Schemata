using System;
using System.Collections.Generic;

namespace Schemata.Scheduling.Foundation.Commands;

/// <summary>Serializable payload for a one-shot job trigger submission.</summary>
/// <param name="Job">Optional canonical or short name of an existing persisted job.</param>
/// <param name="Subject">Optional canonical resource subject associated with the execution.</param>
/// <param name="Variables">Caller-supplied variables preserving exact key casing.</param>
/// <param name="ExecutionUid">Optional caller-assigned execution identifier.</param>
/// <param name="StartTime">Optional UTC due time for the execution.</param>
/// <param name="Method">Optional custom method verb surfaced on the resulting operation.</param>
/// <param name="ArgsJson">Optional serialized typed arguments for the job body.</param>
public sealed record JobTriggerInput(
    string?                         Job,
    string?                         Subject,
    KeyValuePair<string, string?>[] Variables,
    Guid?                           ExecutionUid,
    DateTime?                       StartTime,
    string?                         Method,
    string?                         ArgsJson
);
