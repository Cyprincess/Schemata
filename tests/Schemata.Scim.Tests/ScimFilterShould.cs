using System;
using System.Linq;
using System.Text.Json.Nodes;
using Schemata.Scim.Models;
using Schemata.Scim.Services;
using Xunit;

namespace Schemata.Scim.Tests;

[Trait("Layer", "Unit")]
public sealed class ScimFilterShould
{
    private static readonly JsonObject Resource = new() {
        ["schemas"] = new JsonArray(ScimConstants.UserSchema),
        ["id"] = "user-1",
        ["userName"] = "alice",
        ["displayName"] = "Alice Example",
        ["active"] = true,
        ["name"] = new JsonObject { ["givenName"] = "Alice", ["familyName"] = "Example" },
        ["emails"] = new JsonArray(
            new JsonObject { ["value"] = "alice@work.example", ["type"] = "work", ["primary"] = true },
            new JsonObject { ["value"] = "alice@home.example", ["type"] = "home" }),
        ["meta"] = new JsonObject { ["lastModified"] = "2026-01-02T03:04:05Z" },
    };

    [Theory]
    [InlineData("userName Eq \"alice\"", true)]
    [InlineData("USERNAME eq \"alice\"", true)]
    [InlineData("urn:ietf:params:scim:schemas:core:2.0:User:userName eq \"alice\"", true)]
    [InlineData("userName eq \"ALICE\"", true)]
    [InlineData("id eq \"USER-1\"", false)]
    public void Attribute_Rules_Preserve_Schema_Semantics(string expression, bool expected) {
        var filter = ScimFilterParser.Parse(expression, ScimSchemaRegistry.CoreUser);

        Assert.Equal(expected, ScimFilterEvaluator.Matches(filter, Resource));
    }

    [Theory]
    [InlineData("userName sw \"ali\" and name.familyName co \"amp\"", true)]
    [InlineData("displayName ew \"EXAMPLE\" or userName eq \"bob\"", true)]
    [InlineData("not (userName eq \"bob\") and active eq true", true)]
    [InlineData("userName eq \"bob\" or userName eq \"alice\" and active eq false", false)]
    [InlineData("(userName eq \"bob\" or userName eq \"alice\") and active eq true", true)]
    [InlineData("meta.lastModified gt \"2026-01-01T00:00:00Z\"", true)]
    public void Logical_And_Comparison_Operators_Follow_Rfc_Precedence(string expression, bool expected) {
        var filter = ScimFilterParser.Parse(expression, ScimSchemaRegistry.CoreUser);

        Assert.Equal(expected, ScimFilterEvaluator.Matches(filter, Resource));
    }

    [Fact]
    public void Value_Path_Matches_Subattributes_In_The_Same_Array_Element() {
        var matching = ScimFilterParser.Parse("emails[type eq \"work\" and value ew \"@work.example\"]", ScimSchemaRegistry.CoreUser);
        var mismatch = ScimFilterParser.Parse("emails[type eq \"home\" and value ew \"@work.example\"]", ScimSchemaRegistry.CoreUser);

        Assert.True(ScimFilterEvaluator.Matches(matching, Resource));
        Assert.False(ScimFilterEvaluator.Matches(mismatch, Resource));
    }

    [Theory]
    [InlineData("", null)]
    [InlineData("userName", null)]
    [InlineData("userName regex \"alice\"", "alice")]
    [InlineData("userName eq", null)]
    [InlineData("userName eq\"alice\"", "alice")]
    [InlineData("(userName eq \"alice\"", "alice")]
    [InlineData("unknown eq \"value\"", "\"value\"")]
    [InlineData("active gt false", null)]
    [InlineData("emails.value regex \"alice@work.example\"", "alice@work.example")]
    public void Malformed_Or_Unsupported_Filters_Return_Invalid_Filter(string expression, string? literal) {
        var error = Assert.Throws<ScimProtocolException>(() => ScimFilterParser.Parse(expression, ScimSchemaRegistry.CoreUser));

        Assert.Equal(400, error.Status);
        Assert.Equal(ScimConstants.InvalidFilter, error.ScimType);
        if (literal is not null) {
            Assert.DoesNotContain(literal, error.Detail, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Filter_Depth_Is_Bounded_Before_Evaluation() {
        var expression = "userName pr";
        for (var index = 0; index < 33; index++) {
            expression = "not (" + expression + ")";
        }

        var error = Assert.Throws<ScimProtocolException>(() => ScimFilterParser.Parse(expression, ScimSchemaRegistry.CoreUser));

        Assert.Equal(ScimConstants.InvalidFilter, error.ScimType);
    }

    [Fact]
    public void Projection_Returns_Requested_And_Always_Attributes_But_Never_Password_Or_Version() {
        var resource = Resource.DeepClone().AsObject();
        resource["password"] = "do-not-return";
        resource["meta"]!.AsObject()["version"] = "W/\"secret-version\"";

        var projected = ScimProjection.Apply(resource, [ScimSchemaRegistry.CoreUser], ["name.givenName"], null);

        Assert.Equal("user-1", projected["id"]?.GetValue<string>());
        Assert.Equal("Alice", projected["name"]?["givenName"]?.GetValue<string>());
        Assert.False(projected["name"]!.AsObject().ContainsKey("familyName"));
        Assert.False(projected.ContainsKey("userName"));
        Assert.False(projected.ContainsKey("password"));
        Assert.False(projected.ContainsKey("meta"));
    }

    [Fact]
    public void Projection_Combines_Sibling_Selections_In_Each_Array_Element() {
        var projected = ScimProjection.Apply(Resource, [ScimSchemaRegistry.CoreUser], ["emails.type", "EMAILS.value"], null);
        Assert.Collection(projected["emails"]!.AsArray(),
            work => {
                Assert.Equal("alice@work.example", work?["value"]?.GetValue<string>());
                Assert.Equal("work", work?["type"]?.GetValue<string>());
                Assert.False(work!.AsObject().ContainsKey("primary"));
            },
            home => {
                Assert.Equal("alice@home.example", home?["value"]?.GetValue<string>());
                Assert.Equal("home", home?["type"]?.GetValue<string>());
            });
    }

    [Fact]
    public void Excluded_Attributes_Cannot_Remove_Always_Attributes() {
        var resource = Resource.DeepClone().AsObject();
        resource["meta"]!.AsObject()["version"] = "W/\"omitted\"";
        var projected = ScimProjection.Apply(resource, [ScimSchemaRegistry.CoreUser], null, ["id", "displayName"]);

        Assert.Equal("user-1", projected["id"]?.GetValue<string>());
        Assert.False(projected.ContainsKey("displayName"));
        Assert.Equal("alice", projected["userName"]?.GetValue<string>());
        Assert.False(projected["meta"]!.AsObject().ContainsKey("version"));
    }

    [Fact]
    public void Extension_Uri_Keys_Are_Exact_While_Ordinary_Attribute_Names_Are_CaseInsensitive() {
        const string uri = "urn:example:params:scim:schemas:extension:2.0:Profile";
        var extension = new ScimSchema {
            Id = uri,
            Attributes = [new() { Name = "department", Type = ScimConstants.StringType }],
        };
        var resource = Resource.DeepClone().AsObject();
        resource["schemas"] = new JsonArray(ScimConstants.UserSchema, uri);
        resource[uri] = new JsonObject { ["Department"] = "Engineering" };
        var filter = ScimFilterParser.Parse(uri + ":department eq \"engineering\"", [ScimSchemaRegistry.CoreUser, extension]);

        Assert.True(ScimFilterEvaluator.Matches(filter, resource));

        resource.Remove(uri);
        resource[uri.ToUpperInvariant()] = new JsonObject { ["department"] = "Engineering" };
        Assert.False(ScimFilterEvaluator.Matches(filter, resource));
        Assert.Throws<ScimProtocolException>(() => ScimFilterParser.Parse(
            uri.ToUpperInvariant() + ":department eq \"engineering\"", [ScimSchemaRegistry.CoreUser, extension]));
    }

    [Theory]
    [InlineData(" and ")]
    [InlineData(" or ")]
    public void Parse_Rejects_Flat_Chains_Exceeding_MaxFilterNodes(string separator) {
        var expression = string.Join(separator, Enumerable.Range(0, 40).Select(index => $"userName eq \"user-{index}\""));

        var error = Assert.Throws<ScimProtocolException>(() => ScimFilterParser.Parse(
            expression, 8 * 1024, 32, 20, [ScimSchemaRegistry.CoreUser]));

        Assert.Equal(400, error.Status);
        Assert.Equal(ScimConstants.InvalidFilter, error.ScimType);
    }

    [Fact]
    public void ParsePatchPath_Rejects_Path_Exceeding_MaxFilterLength() {
        const string path = ScimConstants.UserSchema + ":userName";
        var parsed = ScimFilterParser.ParsePatchPath(path, path.Length, 32, 256, [ScimSchemaRegistry.CoreUser]);
        Assert.Equal("userName", parsed.Path.Name);

        var error = Assert.Throws<ScimProtocolException>(() => ScimFilterParser.ParsePatchPath(
            path, path.Length - 1, 32, 256, [ScimSchemaRegistry.CoreUser]));

        Assert.Equal(400, error.Status);
        Assert.Equal(ScimConstants.InvalidPath, error.ScimType);
    }

    [Fact]
    public void Parse_Resolves_Https_Schema_Uri_Prefix_From_Registered_Schemas() {
        const string baseUri = "https://github.com/Cyprincess/Schemata/scim/schemas/2.0/Application";
        const string extensionUri = "https://github.com/Cyprincess/Schemata/scim/schemas/2.0/ApplicationAuthorization";
        var baseSchema = new ScimSchema {
            Id = baseUri,
            Attributes = [new() { Name = "clientName", Type = ScimConstants.StringType }],
        };
        var extensionSchema = new ScimSchema {
            Id = extensionUri,
            Attributes = [new() { Name = "permissions", Type = ScimConstants.StringType, MultiValued = true }],
        };

        var filter = ScimFilterParser.Parse(
            $"{extensionUri}:permissions eq \"e:/Connect/Token\"",
            8 * 1024, 32, 256,
            [baseSchema, extensionSchema]);

        var comparison = Assert.IsType<ScimAttributeExpression>(filter);
        Assert.Equal(extensionUri, comparison.Path.SchemaUri);
        Assert.Equal("permissions", comparison.Path.Attribute.Name);
    }
}
