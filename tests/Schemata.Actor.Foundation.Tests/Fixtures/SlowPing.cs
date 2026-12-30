using System;
using System.Threading.Tasks;
using Schemata.Dispatch;

namespace Schemata.Actor.Foundation.Tests.Fixtures;

public sealed record SlowPing(TimeSpan Delay, TaskCompletionSource? Entered = null) : IRequest<string>;