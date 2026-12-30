using System;
using System.Linq;
using System.Reflection;
using Microsoft.EntityFrameworkCore;

namespace Schemata.Entity.EntityFrameworkCore.Conversions;

internal static class SqliteJsonCollection
{
    internal const string Provider = "Microsoft.EntityFrameworkCore.Sqlite";
    internal static readonly MethodInfo EachMethod = ((Func<string, IQueryable<Element>>)Each).Method;

    internal static void Configure(ModelBuilder model) {
        var element = model.Entity<Element>().HasNoKey().ToView("json_each");
        element.Property(static row => row.Kind).HasColumnName("type");
        element.Property(static row => row.Value).HasColumnName("value");
        model.HasDbFunction(EachMethod).HasName("json_each").IsBuiltIn();
    }

    internal static IQueryable<Element> Each(string collection) =>
        throw new InvalidOperationException("SQLite collection membership requires native SQL translation.");

    internal sealed class Element
    {
        public string? Kind { get; set; }
        public string? Value { get; set; }
    }
}
