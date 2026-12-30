using Schemata.Dispatch;

namespace Schemata.Actor.Foundation.Integration.Tests.Fixtures;

public sealed record ReplyThenThrow(string Reply, string Message) : IRequest<string>;