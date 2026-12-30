using System;
using Schemata.Dispatch;

namespace Schemata.Actor.Foundation.Tests.Fixtures;

public sealed record SlowFail(TimeSpan Delay, string Message) : IRequest<string>;