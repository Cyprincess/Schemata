using System.Collections.Generic;
using Schemata.Dispatch;

namespace Schemata.Actor.Foundation.Integration.Tests.Fixtures;

public sealed record GetOrder : IRequest<IReadOnlyList<int>>;