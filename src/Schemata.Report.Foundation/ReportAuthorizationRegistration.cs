using System;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Schemata.Abstractions.Resource;
using Schemata.Core.Building;
using static Schemata.Abstractions.SchemataConstants;
using Schemata.Dispatch;
using Schemata.Dispatch.Advisors;
using Schemata.Resource.Skeleton.Commands;
using Schemata.Report.Foundation.Commands;
using Schemata.Security.Skeleton.Advisors;

using Schemata.Report.Foundation.Queries;
using Schemata.Report.Skeleton.Models;
using Schemata.Report.Skeleton.Entities;

namespace Schemata.Report.Foundation;

internal static class ReportAuthorizationRegistration
{
    internal static IServiceCollection AddReportAuthentication<TReport, TSnapshot, TChunk>(this IServiceCollection services)
        where TReport : SchemataReport, new()
        where TSnapshot : SchemataReportSnapshot, new()
        where TChunk : SchemataReportSnapshotChunk, new() {
        AddAuthentication<ResourceMethodRequest<TReport, RunReportRequest, ReportResult>, ReportResult>(services, static request => ResourceTarget.Instance(request.Verb, typeof(TReport), request.Name));
        AddGenerateTarget<TReport>(services);
        services.TryAddEnumerable(ServiceDescriptor.Scoped<
            IRequestPipelineAdvisor<ResourceMethodRequest<TReport, GenerateReportRequest, Operation>, Operation>,
            AuthenticationPipelineAdvisor<ResourceMethodRequest<TReport, GenerateReportRequest, Operation>, Operation>>());
        AddAuthentication<ReadSnapshotRequest, ReadSnapshotResponse>(services, static request => ResourceTarget.Instance(Verbs.Read, typeof(TSnapshot), request.CanonicalName ?? request.Name));
        return services;
    }

    internal static IServiceCollection AddReportAuthorization<TReport, TSnapshot, TChunk>(this IServiceCollection services)
        where TReport : SchemataReport, new()
        where TSnapshot : SchemataReportSnapshot, new()
        where TChunk : SchemataReportSnapshotChunk, new() {
        AddAuthorization<ResourceMethodRequest<TReport, RunReportRequest, ReportResult>, ReportResult>(services, static request => ResourceTarget.Instance(request.Verb, typeof(TReport), request.Name));
        AddGenerateTarget<TReport>(services);
        services.TryAddEnumerable(ServiceDescriptor.Scoped<
            IRequestPipelineAdvisor<ResourceMethodRequest<TReport, GenerateReportRequest, Operation>, Operation>,
            AuthorizationPipelineAdvisor<ResourceMethodRequest<TReport, GenerateReportRequest, Operation>, Operation>>());
        AddAuthorization<ReadSnapshotRequest, ReadSnapshotResponse>(services, static request => ResourceTarget.Instance(Verbs.Read, typeof(TSnapshot), request.CanonicalName ?? request.Name));
        return services;
    }

    private static void AddGenerateTarget<TReport>(IServiceCollection services) where TReport : SchemataReport, new() {
        services.TryAddScoped<Func<ResourceMethodRequest<TReport, GenerateReportRequest, Operation>, ResourceTarget>>(sp => request =>
            sp.GetService<ResourceRegistry>() is { } registry
         && registry.TryResolveMethod(typeof(TReport), typeof(IRequestHandler<GenerateReportRequest, Operation>), request.Verb, out var method)
         && method.Scope == ResourceMethodScope.Collection
                ? ResourceTarget.Collection(request.Verb, typeof(TReport), request.Parent)
                : ResourceTarget.Instance(request.Verb, typeof(TReport), request.Name));
    }

    private static void AddAuthentication<TRequest, TResponse>(IServiceCollection services, Func<TRequest, ResourceTarget> resolve)
        where TRequest : IRequest<TResponse>, IRequestPrincipal {
        services.TryAddScoped<Func<TRequest, ResourceTarget>>(_ => resolve);
        services.TryAddEnumerable(ServiceDescriptor.Scoped(typeof(IRequestPipelineAdvisor<TRequest, TResponse>), typeof(AuthenticationPipelineAdvisor<TRequest, TResponse>)));
    }

    private static void AddAuthorization<TRequest, TResponse>(IServiceCollection services, Func<TRequest, ResourceTarget> resolve)
        where TRequest : IRequest<TResponse>, IRequestPrincipal {
        services.TryAddScoped<Func<TRequest, ResourceTarget>>(_ => resolve);
        services.TryAddEnumerable(ServiceDescriptor.Scoped(typeof(IRequestPipelineAdvisor<TRequest, TResponse>), typeof(AuthorizationPipelineAdvisor<TRequest, TResponse>)));
    }
}
