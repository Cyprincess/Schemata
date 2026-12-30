using System;
using System.IO;
using System.Linq;
using System.Runtime.Loader;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;
using Schemata.Abstractions.Entities;
using Xunit;

namespace Schemata.Modeling.Generator.Integration.Tests;

internal static class ModelingCompilation
{
    internal static (Compilation Compilation, GeneratorRunResult Result) Generate(string dsl, string consumer, string? second = null) {
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Select(path => MetadataReference.CreateFromFile(path)).Cast<MetadataReference>().ToList();
        references.Add(MetadataReference.CreateFromFile(typeof(ITimestamp).Assembly.Location));
        var parse = new CSharpParseOptions(LanguageVersion.CSharp12);
        var compilation = CSharpCompilation.Create("Consumer" + Guid.NewGuid().ToString("N"),
            [CSharpSyntaxTree.ParseText(consumer, parse)], references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
        var texts = second is null ? new AdditionalText[] { new Text("first.skm", dsl) } : [new Text("first.skm", dsl), new Text("second.skm", second)];
        GeneratorDriver driver = CSharpGeneratorDriver.Create([new Generator().AsSourceGenerator()], texts, parse);
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var output, out _);
        return (output, driver.GetRunResult().Results.Single());
    }

    internal static string Execute(Compilation compilation) {
        using var stream = new MemoryStream();
        var emitted = compilation.Emit(stream);
        Assert.True(emitted.Success, string.Join(Environment.NewLine, emitted.Diagnostics));
        stream.Position = 0;
        var context = new AssemblyLoadContext(null, isCollectible: true);
        try {
            var assembly = context.LoadFromStream(stream);
            return (string)assembly.GetType("Probe")!.GetMethod("Run")!.Invoke(null, null)!;
        } finally {
            context.Unload();
        }
    }

    private sealed class Text(string path, string content) : AdditionalText
    {
        public override string Path => path;
        public override SourceText GetText(CancellationToken cancellationToken = default) => SourceText.From(content);
    }
}
