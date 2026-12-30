using Schemata.Abstractions.Exceptions;
using Schemata.Common.Errors;
using Schemata.Security.Skeleton.Entities;
using Schemata.Security.Skeleton.Services;
using Xunit;

namespace Schemata.Security.Skeleton.Tests;

public sealed class TokenConflictClassificationShould
{
    [Fact]
    public void Recognize_Only_A_Conflict_Classified_For_The_Actual_Derived_Token_Type() {
        var derived = SchemataResourceErrors.Aborted<CustomToken>();

        Assert.True(SchemataTokenConflicts.IsConflict<CustomToken>(derived));
        Assert.False(SchemataTokenConflicts.IsConflict<SchemataToken>(derived));
        Assert.False(SchemataTokenConflicts.IsConflict<CustomToken>(new AbortedException()));
    }

    private sealed class CustomToken : SchemataToken;
}
