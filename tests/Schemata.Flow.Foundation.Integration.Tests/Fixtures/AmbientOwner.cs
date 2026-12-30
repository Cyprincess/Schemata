using System.Threading;

namespace Schemata.Flow.Foundation.Integration.Tests.Fixtures;

public static class AmbientOwner
{
    public static readonly AsyncLocal<string?> Current = new();
}