#nullable enable

using System;
using System.Security.Claims;
using Schemata.Flow.Skeleton.Models;
using Schemata.Messaging.Skeleton;

namespace Schemata.Flow.Foundation.Commands;

/// <summary>Requests execution of an addressed internal Flow event.</summary>
/// <param name="ProcessCanonicalName">Canonical name of the target process.</param>
/// <param name="Token">Canonical token name addressed by the infrastructure trigger.</param>
/// <param name="Trigger">Event definition that fired.</param>
/// <param name="Payload">Typed event payload.</param>
public sealed record RunEventRequest(
    string           ProcessCanonicalName,
    string?          Token,
    IEventDefinition Trigger,
    object?          Payload
) : ICommand<ProcessSnapshot>, IProcessScoped, IRequestPrincipal
{
    public ClaimsPrincipal? Principal { get; set; }

    /// <summary>Identifies the registration and exact catch that must still be current at delivery.</summary>
    public FlowEventRegistration? Registration { get; init; }
}

/// <summary>Durable event registration identity required to deliver a registered firing.</summary>
/// <param name="Name">Canonical name of the registration.</param>
/// <param name="Version">Generation recorded when the firing was created.</param>
/// <param name="Element">Name of the catch within the process definition.</param>
public sealed record FlowEventRegistration(string Name, Guid Version, string Element);
