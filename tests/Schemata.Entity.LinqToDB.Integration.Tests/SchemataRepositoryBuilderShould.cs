using System;
using LinqToDB;
using LinqToDB.Data;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Entity.Repository;
using Xunit;

namespace Schemata.Entity.LinqToDB.Integration.Tests;

[Trait("Category", "Integration")]
public class SchemataRepositoryBuilderShould
{
    [Fact]
    public void ConnectionFactory_ResolvesDependencies_FromTheCallingScope() {
        var services = new ServiceCollection();
        services.AddScoped<ScopeMarker>();

        var builder = new SchemataRepositoryBuilder(services);
        builder.UseLinqToDb<ScopeBoundConnection>((_, options) => options.UseSQLite("Data Source=:memory:"));
        builder.WithUnitOfWork<ScopeBoundConnection>();

        using var root   = services.BuildServiceProvider();
        using var first  = root.CreateScope();
        using var second = root.CreateScope();

        using var firstConnection = first.ServiceProvider.GetRequiredService<Func<ScopeBoundConnection>>()();
        using var firstAgain = first.ServiceProvider.GetRequiredService<Func<ScopeBoundConnection>>()();
        using var secondConnection = second.ServiceProvider.GetRequiredService<Func<ScopeBoundConnection>>()();

        Assert.Same(firstConnection.Marker, firstAgain.Marker);
        Assert.NotSame(firstConnection.Marker, secondConnection.Marker);

        using var uow = first.ServiceProvider.GetRequiredService<IUnitOfWork<ScopeBoundConnection>>();
        Assert.Same(firstConnection.Marker, uow.Context.Marker);
    }

    [Fact]
    public void ConnectionFactory_CreatesFreshConnection_PerInvocation() {
        var services = new ServiceCollection();
        services.AddScoped<ScopeMarker>();

        var builder = new SchemataRepositoryBuilder(services);
        builder.UseLinqToDb<ScopeBoundConnection>((_, options) => options.UseSQLite("Data Source=:memory:"));

        using var root  = services.BuildServiceProvider();
        using var scope = root.CreateScope();

        var factory        = scope.ServiceProvider.GetRequiredService<Func<ScopeBoundConnection>>();
        using (var first = factory()) {
            first.Execute("CREATE TEMP TABLE connection_marker (value INTEGER)");
            first.Execute("INSERT INTO connection_marker VALUES (17)");
            Assert.Equal(17, first.Execute<int>("SELECT value FROM connection_marker"));

            using var second = factory();
            Assert.Equal(0, second.Execute<int>("SELECT COUNT(*) FROM sqlite_temp_master WHERE name = 'connection_marker'"));
        }

        using var third = factory();
        Assert.Equal(0, third.Execute<int>("SELECT COUNT(*) FROM sqlite_temp_master WHERE name = 'connection_marker'"));
    }

    #region Nested type: ScopeMarker

    private sealed class ScopeMarker { }

    #endregion

    #region Nested type: ScopeBoundConnection

    private sealed class ScopeBoundConnection : DataConnection
    {
        public ScopeBoundConnection(DataOptions options, ScopeMarker marker) : base(options) {
            Marker = marker;
        }

        public ScopeMarker Marker { get; }
    }

    #endregion
}
