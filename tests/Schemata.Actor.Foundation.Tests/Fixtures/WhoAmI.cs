using System;
using Schemata.Dispatch;

namespace Schemata.Actor.Foundation.Tests.Fixtures;

public sealed record WhoAmI : IRequest<Guid>;