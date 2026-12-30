using System;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Flow.Skeleton.Entities;
using Schemata.Flow.Skeleton.Models;

namespace Schemata.Tests.FlowTransport;

internal static class FlowLinkSeed
{
    internal static async Task<(string Process, string Token, string Transition)> SeedAsync(IServiceProvider services) {
        var suffix    = Guid.NewGuid().ToString("n");
        var process   = $"link-{suffix}";
        var token     = $"token-{suffix}";
        var transition = $"transition-{suffix}";

        using var scope    = services.CreateScope();
        var       database = scope.ServiceProvider.GetRequiredService<TestDbContext>();
        database.Processes.Add(new SchemataProcess {
            Uid = Guid.NewGuid(), Name = process, CanonicalName = $"processes/{process}",
            DefinitionName = "link-definition", DefinitionVersion = "one", State = "Running",
        });
        database.ProcessTokens.Add(new SchemataProcessToken {
            Uid = Guid.NewGuid(), Name = token, CanonicalName = $"processes/{process}/tokens/{token}",
            Process = $"processes/{process}", Spawner = $"processes/{process}/tokens/{token}", ScopeName = string.Empty, StateName = "task", WaitingAtName = "catch",
        });
        database.ProcessTransitions.Add(new SchemataProcessTransition {
            Uid = Guid.NewGuid(), Name = transition, CanonicalName = $"processes/{process}/transitions/{transition}",
            Process = $"processes/{process}", Token = $"processes/{process}/tokens/{token}", Event = "advance", Kind = TransitionKind.Move,
        });
        await database.SaveChangesAsync();

        return (process, token, transition);
    }
}
