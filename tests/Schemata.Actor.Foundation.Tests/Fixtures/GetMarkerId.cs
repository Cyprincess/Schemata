using System;
using Schemata.Dispatch;

namespace Schemata.Actor.Foundation.Tests.Fixtures;

public sealed record GetMarkerId : IRequest<Guid>;