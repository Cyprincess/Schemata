using Schemata.Dispatch;

namespace Schemata.Actor.Foundation.Integration.Tests.Fixtures;

/// <summary>A request whose reply proves a normal receive ran.</summary>
public sealed record AskEcho : IRequest<string>;