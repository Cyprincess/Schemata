using System;
using System.Threading.Tasks;
using Schemata.Dispatch;

namespace Schemata.Actor.Foundation.Integration.Tests.Fixtures;

public sealed record SlowPing(TimeSpan Delay, TaskCompletionSource? Entered = null) : IRequest<string>;