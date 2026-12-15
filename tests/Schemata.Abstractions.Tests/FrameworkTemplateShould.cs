using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Resources;
using System.Threading.Tasks;
using Schemata.Abstractions.Errors;
using Schemata.Abstractions.Exceptions;
using Xunit;

namespace Schemata.Abstractions.Tests;

[Trait("Category", "Unit")]
public sealed class FrameworkTemplateShould
{
    [Trait("Layer", "Unit")]
    [Theory]
    [InlineData("en-US", "The parent 'publishers/1' is invalid.")]
    [InlineData("fr", "Le parent 'publishers/1' n'est pas valide.")]
    public void ParentRejection_RendersNamedArguments_AndLocalizesSatelliteCulture(string locale, string expected) {
        var error = new InvalidArgumentException(SchemataResources.INVALID_PARENT,
            new Dictionary<string, string?> { ["parent"] = "publishers/1" });
        var response = Assert.IsType<ErrorResponse>(error.CreateErrorResponse(locale: locale));
        Assert.Equal("The parent 'publishers/1' is invalid.", response.Error!.Message);
        Assert.Equal("INVALID_ARGUMENT", response.Error.Status);
        var details = response.Error.Details;
        Assert.NotNull(details);
        var info = Assert.Single(details.OfType<ErrorInfoDetail>());
        Assert.Equal(SchemataResources.INVALID_PARENT, info.Reason);
        Assert.Equal("publishers/1", info.Metadata!["parent"]);
        Assert.Equal(expected, Assert.Single(details.OfType<LocalizedMessageDetail>()).Message);
    }

    [Trait("Layer", "Unit")]
    [Fact]
    public void TryGetString_ReturnsNull_ForMissingOrEmptyKeys() {
        Assert.Null(LocalizedMessageFormatter.TryGetString(null, CultureInfo.InvariantCulture));
        Assert.Null(LocalizedMessageFormatter.TryGetString(string.Empty, CultureInfo.InvariantCulture));
        Assert.Null(LocalizedMessageFormatter.TryGetString("NON_EXISTENT_RESOURCE_KEY_9F3A", CultureInfo.GetCultureInfo("fr")));
    }

    [Trait("Layer", "Unit")]
    [Fact]
    public void Register_DeduplicatesByBaseName_AndResolvesExternalSatelliteCulture() {
        const string baseName = "Schemata.Tests.DedupResources";
        const string keyA     = "EXTERNAL_DOMAIN_KEY_A";
        const string keyB     = "EXTERNAL_DOMAIN_KEY_B";
        var first = new StubResourceManager(baseName, new() {
            [("", keyA)]   = "External '{item}' failed.",
            [("fr", keyA)] = "Échec externe pour '{item}'.",
        });
        var duplicateBaseName = new StubResourceManager(baseName, new() {
            [("", keyB)] = "Should never be registered.",
        });

        LocalizedMessageFormatter.Register(first);
        LocalizedMessageFormatter.Register(duplicateBaseName);

        Assert.Null(LocalizedMessageFormatter.TryGetString(keyB, CultureInfo.InvariantCulture));

        var error    = new FailedPreconditionException(keyA, new Dictionary<string, string?> { ["item"] = "alpha" });
        var response = Assert.IsType<ErrorResponse>(error.CreateErrorResponse(locale: "fr"));

        Assert.Equal("External 'alpha' failed.", response.Error!.Message);
        Assert.Equal("Échec externe pour 'alpha'.", Assert.Single(response.Error.Details!.OfType<LocalizedMessageDetail>()).Message);
    }

    [Trait("Layer", "Unit")]
    [Fact]
    public async Task Register_AndTryGetString_AreSafeUnderConcurrency() {
        const int writerCount = 8;
        var prefix            = $"Schemata.Tests.Concurrent.{System.Guid.NewGuid():N}";
        var tasks             = new List<Task>();

        for (var i = 0; i < writerCount; i++) {
            var index = i;
            tasks.Add(Task.Run(() => {
                var key = $"CONCURRENT_KEY_{prefix}_{index}";
                var manager = new StubResourceManager($"{prefix}.{index}", new() {
                    [("", key)]   = $"value-{index}",
                    [("fr", key)] = $"valeur-{index}",
                });
                LocalizedMessageFormatter.Register(manager);
                _ = LocalizedMessageFormatter.TryGetString(key, CultureInfo.GetCultureInfo("fr"));
            }));
        }

        for (var i = 0; i < writerCount; i++) {
            var index = i;
            tasks.Add(Task.Run(() => {
                var key = $"CONCURRENT_KEY_{prefix}_{index}";
                _ = LocalizedMessageFormatter.TryGetString(key, CultureInfo.InvariantCulture);
                _ = LocalizedMessageFormatter.TryGetString(SchemataResources.INVALID_PARENT, CultureInfo.GetCultureInfo("fr"));
            }));
        }

        await Task.WhenAll(tasks);

        for (var i = 0; i < writerCount; i++) {
            var key = $"CONCURRENT_KEY_{prefix}_{i}";
            Assert.Equal($"value-{i}", LocalizedMessageFormatter.TryGetString(key, CultureInfo.InvariantCulture));
            Assert.Equal($"valeur-{i}", LocalizedMessageFormatter.TryGetString(key, CultureInfo.GetCultureInfo("fr")));
        }
    }

    private sealed class StubResourceManager(string baseName, Dictionary<(string Culture, string Key), string> entries)
        : ResourceManager
    {
        public override string BaseName => baseName;

        public override string? GetString(string name, CultureInfo? culture) {
            var cultureName = culture?.Name ?? string.Empty;
            if (entries.TryGetValue((cultureName, name), out var value)) {
                return value;
            }

            return entries.TryGetValue((string.Empty, name), out var fallback) ? fallback : null;
        }
    }
}
