using System;
using System.Collections.Generic;
using Schemata.Authorization.Foundation.Services;
using Schemata.Authorization.Skeleton.Services;
using Xunit;
using static Schemata.Authorization.Skeleton.AuthorizationConstants;

namespace Schemata.Authorization.Foundation.Tests;

public class GrantKindShould
{
    [Fact]
    public void Map_Password_Grant_And_None_Response_Flow_To_EndUser_Kind() {
        Assert.Equal(GrantSubjectKinds.EndUser, AuthorizationGrantContexts.KindOf("users/u-1", GrantTypes.Password));
        var noneSource = AuthorizationGrantContexts.SourceForResponseTypes(
            new HashSet<string>(StringComparer.Ordinal) { ResponseTypes.None });
        Assert.Equal(ResponseTypes.None, noneSource);
        Assert.Equal(GrantSubjectKinds.EndUser, AuthorizationGrantContexts.KindOf("users/u-1", noneSource));
    }

}
