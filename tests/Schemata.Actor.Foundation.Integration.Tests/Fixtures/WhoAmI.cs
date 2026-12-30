using System;
using Schemata.Dispatch;

namespace Schemata.Actor.Foundation.Integration.Tests.Fixtures;

public sealed record WhoAmI : IRequest<Guid>;