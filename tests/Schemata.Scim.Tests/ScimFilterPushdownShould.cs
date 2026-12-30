using System.Collections.Generic;
using Schemata.Scim.Models;
using Schemata.Scim.Services;
using Xunit;

namespace Schemata.Scim.Tests;

public sealed class ScimFilterPushdownShould
{
    [Theory]
    [InlineData("meta.created eq \"2025-01-01\" or active eq true")]
    [InlineData("userName eq \"Ignored\" or externalId eq \"ignored\"")]
    public void Collect_Conjunctive_String_Equalities_For_Filter_Pushdown(string disjunction) {
        var filter = ScimFilterParser.Parse(
            $"userName eq \"Alice\" and (externalId eq \"ext-1\" and ({disjunction}))",
            8192,
            32,
            256,
            [ScimSchemaRegistry.CoreUser]);

        var userNames = new List<string>();
        var externalIds = new List<string>();
        ScimFilterPushdown.CollectEqualities(filter, "username", userNames);
        ScimFilterPushdown.CollectEqualities(filter, "externalId", externalIds);

        Assert.Equal(["Alice"], userNames);
        Assert.Equal(["ext-1"], externalIds);
    }
}
