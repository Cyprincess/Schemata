using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Moq;
using Schemata.Abstractions.Advisors;
using Schemata.Authorization.Foundation.Advisors;
using Schemata.Authorization.Foundation.Authentication;
using Schemata.Authorization.Foundation.Services;
using Schemata.Authorization.Skeleton;
using Schemata.Authorization.Skeleton.Entities;
using Schemata.Authorization.Skeleton.Managers;
using Schemata.Authorization.Skeleton.Models;
using Schemata.Entity.Repository;
using Xunit;
using static Schemata.Abstractions.SchemataConstants;
using static Schemata.Authorization.Skeleton.AuthorizationConstants;

namespace Schemata.Authorization.Foundation.Tests;

public class PublicSubjectTranslationShould
{
    [Fact]
    public async Task Pass_Public_Subject_Through_Without_Querying_Mappings() {
        var repository = new Mock<IRepository<SchemataSubjectMapping>>(MockBehavior.Strict);
        using var services = new ServiceCollection().BuildServiceProvider();
        var translator = new PairwiseSubjectTranslator<SchemataApplication, SchemataSubjectMapping>(
            Mock.Of<IApplicationManager<SchemataApplication>>(),
            new SubjectIdentifierService(Options.Create(new SchemataAuthorizationOptions())),
            repository.Object,
            Mock.Of<IResourceMutation<SchemataSubjectMapping>>(),
            services);
        Assert.Equal("users/alice", await translator.EnsureMappingAsync(new() { SubjectType = SubjectTypes.Public }, "users/alice"));
    }
}
