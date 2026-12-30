using System;
using LinqToDB;
using LinqToDB.Data;
using LinqToDB.Mapping;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Schemata.Entity.LinqToDB;
using Schemata.Entity.Repository;
using Schemata.Scheduling.Skeleton.Entities;

namespace Schemata.Tests;

internal sealed class LinqToDbSchedulingDatabase : IDisposable
{
    private readonly SqliteConnection _keepAlive;
    private readonly DataOptions _options;

    internal LinqToDbSchedulingDatabase() {
        var connectionString = $"Data Source=schedule-links-{Guid.NewGuid():N};Mode=Memory;Cache=Shared;Pooling=False";
        var mapping = new MappingSchema();
        mapping.AddMetadataReader(new SystemComponentModelDataAnnotationsSchemaAttributeReader());
        var columns = new FluentMappingBuilder(mapping);
        columns.Entity<SchemataJob>().Property(row => row.Key).HasAttribute(new ColumnAttribute { DbType = "TEXT COLLATE NOCASE" });
        columns.Entity<SchemataJobExecution>().Property(row => row.Job).HasAttribute(new ColumnAttribute { DbType = "TEXT COLLATE NOCASE" });
        columns.Build();
        _options = new DataOptions().UseSQLite(connectionString).UseMappingSchema(mapping);

        _keepAlive = new(connectionString);
        try {
            _keepAlive.Open();
            using var database = Open();
            database.CreateTable<SchemataJob>();
            database.CreateTable<SchemataJobExecution>();
        } catch {
            _keepAlive.Dispose();
            throw;
        }
    }

    internal DataConnection Open() => new(_options);

    internal void Register(IServiceCollection services) {
        services.AddSingleton<Func<DataConnection>>(_ => Open);
        services.AddScoped<IUnitOfWork<DataConnection>, LinqToDbUnitOfWork<DataConnection>>();
        services.RemoveAll<IRepository<SchemataJob>>();
        services.RemoveAll<IRepository<SchemataJobExecution>>();
        services.AddRepository<SchemataJob, LinqToDbRepository<DataConnection, SchemataJob>>();
        services.AddRepository<SchemataJobExecution, LinqToDbRepository<DataConnection, SchemataJobExecution>>();
    }

    public void Dispose() => _keepAlive.Dispose();
}
