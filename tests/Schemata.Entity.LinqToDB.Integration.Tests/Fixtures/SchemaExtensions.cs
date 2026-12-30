using System;
using System.ComponentModel.DataAnnotations.Schema;
using System.Linq;
using System.Reflection;
using LinqToDB;
using LinqToDB.Data;
using Schemata.Abstractions.Entities;

namespace Schemata.Entity.LinqToDB.Integration.Tests.Fixtures;

internal static class SchemaExtensions
{
    internal static void CreateTableWithIndexes<TEntity>(this DataConnection connection)
        where TEntity : class {
        connection.CreateTable<TEntity>(tableOptions: TableOptions.CreateIfNotExists);

        var table = typeof(TEntity).GetCustomAttribute<TableAttribute>()?.Name ?? typeof(TEntity).Name;
        foreach (var index in typeof(TEntity).GetCustomAttributes<IndexAttribute>()) {
            var name = Quote($"IX_{table}_{string.Join("_", index.Properties)}");
            var columns = string.Join(", ", index.Properties.Select(Quote));
            var unique = index.IsUnique ? "UNIQUE " : string.Empty;
            connection.Execute($"CREATE {unique}INDEX IF NOT EXISTS {name} ON {Quote(table)} ({columns})");
        }
    }

    private static string Quote(string value) => $"\"{value.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";
}
