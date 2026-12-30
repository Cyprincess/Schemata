using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;
using Schemata.Abstractions.Advisors;
using Xunit;

namespace Schemata.Advice.Generator.Integration.Tests;

public sealed class AdviceRunnerGenerationShould
{
    [Theory]
    [InlineData("file interface ILocal : IAdvisor<string>;", "Consumer.ILocal")]
    [InlineData("file class Owner { public interface ILocal : IAdvisor<string>; }", "Consumer.Owner.ILocal")]
    public void Diagnose_File_Local_Advisor_At_Its_Current_Declaration(string declaration, string advisorName) {
        var source = "using Schemata.Abstractions.Advisors;\nnamespace Consumer;\n" + declaration;
        var parse = new CSharpParseOptions(LanguageVersion.Preview);
        var original = CSharpSyntaxTree.ParseText(source, parse, "Advisor.cs");
        var input = CreateCompilation([original]);
        GeneratorDriver driver = CSharpGeneratorDriver.Create([new AdvicePipelineGenerator().AsSourceGenerator()], parseOptions: parse);

        driver = driver.RunGeneratorsAndUpdateCompilation(input, out var output, out var firstDiagnostics);
        var first = Assert.Single(firstDiagnostics, diagnostic => diagnostic.Id == "SKA001");
        Assert.Contains($"'{advisorName}'", first.GetMessage());
        Assert.Same(original, first.Location.SourceTree);
        Assert.Equal(2, first.Location.GetLineSpan().StartLinePosition.Line);
        Assert.Empty(output.GetDiagnostics().Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));

        var movedSource = "\n\n" + source;
        var moved = original.WithChangedText(SourceText.From(movedSource));
        driver.RunGeneratorsAndUpdateCompilation(input.ReplaceSyntaxTree(original, moved), out var updated, out var movedDiagnostics);

        var diagnostic = Assert.Single(movedDiagnostics, value => value.Id == "SKA001");
        Assert.Same(moved, diagnostic.Location.SourceTree);
        Assert.Equal(new TextSpan(movedSource.IndexOf("ILocal", StringComparison.Ordinal), "ILocal".Length), diagnostic.Location.SourceSpan);
        Assert.Equal(4, diagnostic.Location.GetLineSpan().StartLinePosition.Line);
        using var assembly = new MemoryStream();
        var emitted = updated.Emit(assembly);
        Assert.True(emitted.Success, string.Join(Environment.NewLine, emitted.Diagnostics));
    }

    private static CSharpCompilation CreateCompilation(IEnumerable<SyntaxTree> trees) {
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
                         .Split(Path.PathSeparator)
                         .Select(path => MetadataReference.CreateFromFile(path))
                         .Cast<MetadataReference>()
                         .ToList();

        references.Add(MetadataReference.CreateFromFile(typeof(IAdvisor).Assembly.Location));
        references.Add(MetadataReference.CreateFromFile(typeof(Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions).Assembly.Location));

        references.Add(MetadataReference.CreateFromFile(typeof(AdvicePipeline<>).Assembly.Location));

        return CSharpCompilation.Create(
            "AdviceRunners" + Guid.NewGuid().ToString("N"),
            trees,
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
    }
}
