using System;
using System.Data.Common;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Resource;
using Schemata.Authorization.Foundation.Managers;
using Schemata.Authorization.Foundation.Mutations;
using Schemata.Entity.EntityFrameworkCore;
using Schemata.Abstractions.Exceptions;
using Schemata.Authorization.Integration.Tests.Fixtures;
using Schemata.Authorization.Skeleton.Entities;
using Schemata.Authorization.Skeleton.Managers;
using Schemata.Entity.Repository;
using Schemata.Messaging.Skeleton;
using Schemata.Resource.Skeleton.Commands;
using Schemata.Security.Skeleton.Entities;
using Schemata.Security.Skeleton.Services;
using Xunit;

namespace Schemata.Authorization.Integration.Tests;

[Trait("Category", "Integration")]
public class ApplicationLifecycleShould(WebAppFactory factory) : IClassFixture<WebAppFactory>
{
    [Fact]
    public async Task ARealMetadataChangeStillInvalidatesAnOlderDeletionSnapshot() {
        using var host = factory.WithEnvironment("Testing");
        using var first = host.Services.CreateScope();
        using var second = host.Services.CreateScope();
        var initial = first.ServiceProvider.GetRequiredService<IApplicationManager<SchemataApplication>>();
        var later = second.ServiceProvider.GetRequiredService<IApplicationManager<SchemataApplication>>();
        var application = new SchemataApplication { ClientId = "metadata-conflict" };
        await initial.CreateAsync(application);
        var edited = (await later.FindByClientIdAsync(application.ClientId))!;
        edited.ClientUri = "https://updated.example";
        await later.UpdateAsync(edited);

        await Assert.ThrowsAsync<AbortedException>(() => initial.DeleteAsync(application));
        Assert.Equal(edited.ClientUri, (await later.FindByClientIdAsync(application.ClientId))!.ClientUri);
    }

    [Fact]
    public async Task ConcurrentPublicationKeepsApplicationStampAndBothTokens() {
        var path = NewDatabasePath();
        try {
            using var host = factory.WithEnvironment("Testing").WithSqliteFile(path);
            using var scope = host.Services.CreateScope();
            var manager = scope.ServiceProvider.GetRequiredService<IApplicationManager<SchemataApplication>>();
            var app = new SchemataApplication { ClientId = "concurrent-publication" };
            await manager.CreateAsync(app);
            using var firstScope = host.Services.CreateScope();
            using var secondScope = host.Services.CreateScope();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var first = Task.Run(async () => {
                await start.Task.WaitAsync(timeout.Token);
                return await PublishAsync<SchemataApplication>(firstScope.ServiceProvider, app.CanonicalName, timeout.Token);
            });
            var second = Task.Run(async () => {
                await start.Task.WaitAsync(timeout.Token);
                return await PublishAsync<SchemataApplication>(secondScope.ServiceProvider, app.CanonicalName, timeout.Token);
            });
            start.SetResult();
            var published = await Task.WhenAll(first, second);

            await using var verify = await scope.ServiceProvider.GetRequiredService<IDbContextFactory<AuthorizationDbContext>>().CreateDbContextAsync();
            Assert.Equal(app.Timestamp, (await verify.Applications.SingleAsync(a => a.Uid == app.Uid)).Timestamp);
            var actual = await verify.Tokens.Where(t => t.Application == app.CanonicalName).Select(t => t.Uid).ToListAsync();
            Assert.Equal(published.Select(t => t.Uid).Order(), actual.Order());
        } finally {
            File.Delete(path);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task DeletionAndPublication_DoNotLeaveAnOrphanedToken(bool publicationFirst, bool softDelete) {
        var path = NewDatabasePath();
        try {
            var gate = new SaveGate();
            using var host = factory.WithEnvironment("Testing").WithSqliteFile(path).WithServices(services => {
                services.AddSingleton<IInterceptor>(gate);
                services.AddSingleton<IInterceptor>(new BeginGate(gate));
                services.AddRepository<SoftApplication, EfCoreRepository<AuthorizationDbContext, SoftApplication>>();
                services.AddScoped<IResourceMutation<SoftApplication>,
                    ApplicationResourceMutation<SoftApplication, SchemataAuthorization, SchemataSubjectMapping, SchemataSecurity, SchemataToken>>();
                services.AddScoped<IApplicationManager<SoftApplication>, SchemataApplicationManager<SoftApplication, SchemataAuthorization>>();
            });
            if (softDelete) {
                await RaceAsync(host, gate, new SoftApplication { Name = "race", ClientId = "race-soft" }, publicationFirst);
            } else {
                await RaceAsync(host, gate, new SchemataApplication { Name = "race", ClientId = "race-hard" }, publicationFirst);
            }
        } finally {
            File.Delete(path);
        }
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task ManagementPublicationAndApplicationDeletionShareTheFence(bool publicationFirst, bool dispatch) {
        var path = NewDatabasePath();
        try {
            var gate = new SaveGate();
            using var host = factory.WithEnvironment("LifecycleManagement").WithSqliteFile(path).WithServices(services => {
                services.AddSingleton<IInterceptor>(gate);
                services.AddSingleton<IInterceptor>(new BeginGate(gate));
            });
            await RaceAsync(host, gate, new SchemataApplication { Name = "managed-race", ClientId = "managed-race" },
                publicationFirst, dispatch ? PublicationPath.Dispatch : PublicationPath.Mutation);
        } finally {
            File.Delete(path);
        }
    }

    private enum PublicationPath { Protocol, Mutation, Dispatch }

    private static async Task RaceAsync<TApp>(
        WebAppFactory host, SaveGate gate, TApp app, bool publicationFirst, PublicationPath path = PublicationPath.Protocol)
        where TApp : SchemataApplication, new() {
        using var deletion = host.Services.CreateScope();
        using var publication = host.Services.CreateScope();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = deadline.Token;
        var manager = deletion.ServiceProvider.GetRequiredService<IApplicationManager<TApp>>();
        await manager.CreateAsync(app, ct);

        var token = new SchemataToken { Application = app.CanonicalName, ReferenceId = Guid.NewGuid().ToString("N") };
        gate.Arm(publicationFirst
            ? entity => entity is SchemataToken candidate && candidate.ReferenceId == token.ReferenceId
            : entity => entity is TApp candidate && candidate.Uid == app.Uid);
        async Task PublishAsync() {
            var services = publication.ServiceProvider;
            if (path == PublicationPath.Dispatch) {
                var dispatcher = services.GetRequiredService<IRequestDispatcher>();
                var result = await dispatcher.SendAsync<CreateResourceRequest<SchemataToken, SchemataToken, SchemataToken>, CreateResultBase<SchemataToken>>(
                    new(token, null), ct);
                Assert.Equal(token.ReferenceId, result.Detail?.ReferenceId);
                return;
            }
            if (path == PublicationPath.Mutation) {
                var mutation = services.GetRequiredService<IResourceMutation<SchemataToken>>();
                Assert.Equal(MutationResult.Applied, await mutation.CreateAsync(token, ct: ct));
                return;
            }

            var issuer = services.GetRequiredService<IApplicationManager<TApp>>();
            var tokens = services.GetRequiredService<ITokenStore<SchemataToken>>();
            await tokens.CreateAsync(token, ct, (transaction, cancellation) => issuer.EnlistTokenPublicationAsync(transaction, [token], cancellation));
        }
        async Task DeleteAsync() {
            if (path == PublicationPath.Dispatch) {
                var dispatcher = deletion.ServiceProvider.GetRequiredService<IRequestDispatcher>();
                await dispatcher.SendAsync<DeleteResourceRequest<TApp, TApp>, DeleteResultBase<TApp>>(
                    new(app.CanonicalName!, null, null), ct);
            } else if (app is ISoftDelete soft) {
                soft.DeleteTime = DateTime.UtcNow;
                await manager.UpdateAsync(app, ct);
            } else {
                await manager.DeleteAsync(app, ct);
            }
        }

        var winner = Task.Run(publicationFirst ? (Func<Task>)PublishAsync : DeleteAsync, ct);
        Task? contender = null;
        try {
            Assert.Equal(System.Data.IsolationLevel.Serializable, await gate.Entered.Task.WaitAsync(ct));
            contender = Task.Run(publicationFirst ? (Func<Task>)DeleteAsync : PublishAsync, ct);
            await gate.Contender.Task.WaitAsync(ct);
        } finally {
            gate.Resume.TrySetResult();
            await winner.WaitAsync(ct);
        }
        Assert.NotNull(contender);
        if (publicationFirst) await contender.WaitAsync(ct);
        else await Assert.ThrowsAsync<AbortedException>(() => contender.WaitAsync(ct));

        await using var verify = await deletion.ServiceProvider.GetRequiredService<IDbContextFactory<AuthorizationDbContext>>().CreateDbContextAsync(ct);
        Assert.False(await verify.Tokens.AnyAsync(t => t.Application == app.CanonicalName, ct));
        if (app is ISoftDelete) {
            Assert.NotNull((await verify.SoftApplications.SingleAsync(a => a.Uid == app.Uid, ct)).DeleteTime);
        } else {
            Assert.False(await verify.Applications.AnyAsync(a => a.Uid == app.Uid, ct));
        }
    }

    private static async Task<SchemataToken> PublishAsync<TApp>(IServiceProvider services, string? name, CancellationToken ct)
        where TApp : SchemataApplication {
        var manager = services.GetRequiredService<IApplicationManager<TApp>>();
        var store = services.GetRequiredService<ITokenStore<SchemataToken>>();
        var token = new SchemataToken { Application = name, ReferenceId = Guid.NewGuid().ToString("N") };
        await store.CreateAsync(token, ct, (transaction, cancellation) => manager.EnlistTokenPublicationAsync(transaction, [token], cancellation));
        return token;
    }

    private static string NewDatabasePath() => Path.Combine(Path.GetTempPath(), $"schemata-lifecycle-{Guid.NewGuid():N}.db");

    private sealed class SaveGate : SaveChangesInterceptor {
        private Func<object, bool>? _isTarget;
        public TaskCompletionSource<System.Data.IsolationLevel?> Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Contender { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Arm(Func<object, bool> isTarget) => _isTarget = isTarget;

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default
        ) {
            if (eventData.Context is { } context && _isTarget is { } isTarget
             && context.ChangeTracker.Entries().Any(entry => isTarget(entry.Entity) && entry.State is not EntityState.Unchanged)) {
                Entered.TrySetResult(context.Database.CurrentTransaction?.GetDbTransaction().IsolationLevel);
                await Resume.Task.WaitAsync(cancellationToken);
            }
            return result;
        }
    }

    private sealed class BeginGate(SaveGate gate) : DbTransactionInterceptor {
        public override InterceptionResult<DbTransaction> TransactionStarting(
            DbConnection connection, TransactionStartingEventData eventData, InterceptionResult<DbTransaction> result
        ) {
            if (gate.Entered.Task.IsCompleted) gate.Contender.TrySetResult();
            return result;
        }

        public override ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(
            DbConnection connection, TransactionStartingEventData eventData, InterceptionResult<DbTransaction> result,
            CancellationToken cancellationToken = default
        ) => new(TransactionStarting(connection, eventData, result));
    }

    [System.ComponentModel.DataAnnotations.Schema.Table("SoftApplications")]
    [CanonicalName("softApplications/{application}")]
    [Schemata.Abstractions.Entities.PrimaryKey(nameof(Uid))]
    public sealed class SoftApplication : SchemataApplication, ISoftDelete {
        public DateTime? DeleteTime { get; set; }
        public DateTime? PurgeTime { get; set; }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FenceTokenOwner_FromParentOrAuthorizationReference(bool parentOnly) {
        using var host = factory.WithEnvironment("Testing");
        using var scope = host.Services.CreateScope();
        var manager = scope.ServiceProvider.GetRequiredService<IApplicationManager<SchemataApplication>>();
        var application = new SchemataApplication { ClientId = "indirect-owner" };
        await manager.CreateAsync(application);
        var grants = scope.ServiceProvider.GetRequiredService<IAuthorizationManager<SchemataAuthorization>>();
        var grant = new SchemataAuthorization { Application = application.CanonicalName };
        await grants.CreateAsync(grant);
        var current = (await manager.FindByClientIdAsync(application.ClientId))!;
        var originalStamp = current.Timestamp;
        var store = scope.ServiceProvider.GetRequiredService<ITokenStore<SchemataToken>>();
        var token = new SchemataToken {
            Parent = parentOnly ? application.CanonicalName : null,
            Authorization = parentOnly ? null : grant.CanonicalName,
        };
        await store.CreateAsync(token, default, (transaction, ct) => manager.EnlistTokenPublicationAsync(transaction, [token], ct));
        await using var verify = await scope.ServiceProvider.GetRequiredService<IDbContextFactory<AuthorizationDbContext>>().CreateDbContextAsync();
        Assert.Equal(originalStamp, (await verify.Applications.SingleAsync(a => a.Uid == application.Uid)).Timestamp);
        Assert.True(await verify.Tokens.AnyAsync(t => t.Uid == token.Uid));
        await manager.DeleteAsync(current);
        Assert.False(await verify.Tokens.AnyAsync(t => t.Uid == token.Uid));
    }

    [Fact]
    public async Task ReuseScopedManager_AfterLifecycleTransactions() {
        using var host = factory.WithEnvironment("Testing");
        using var scope = host.Services.CreateScope();
        var manager = scope.ServiceProvider.GetRequiredService<IApplicationManager<SchemataApplication>>();
        var first = new SchemataApplication { ClientId = "reuse-first" };
        var second = new SchemataApplication { ClientId = "reuse-second" };
        await manager.CreateAsync(first);
        await manager.DeleteAsync(first);
        await manager.CreateAsync(second);
        second.ClientUri = "https://updated.example";
        await manager.UpdateAsync(second);
        await manager.DeleteAsync(second);
        await using var verify = await scope.ServiceProvider.GetRequiredService<IDbContextFactory<AuthorizationDbContext>>().CreateDbContextAsync();
        Assert.False(await verify.Applications.AnyAsync(a => a.ClientId == "reuse-first" || a.ClientId == "reuse-second"));
    }
}
