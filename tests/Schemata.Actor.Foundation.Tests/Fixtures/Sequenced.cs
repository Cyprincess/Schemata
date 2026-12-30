using Schemata.Dispatch;

namespace Schemata.Actor.Foundation.Tests.Fixtures;

public sealed record Sequenced(int Index) : IRequest<int>;