using Microsoft.Extensions.DependencyInjection.Extensions;
using Schemata.Abstractions.Entities;
using Schemata.Messaging.Skeleton;
using Schemata.Messaging.Skeleton.Advisors;
using Schemata.Validation.Skeleton.Advisors;

// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
///     Extension methods for installing request and stream validation pipeline advisors.
/// </summary>
public static class ServiceCollectionExtensions
{
    /// <summary>
    ///     Installs <see cref="RequestValidationPipelineAdvisor{TRequest,TResponse}" /> and
    ///     <see cref="AdviceValidationErrors{T}" /> for <typeparamref name="TRequest" />.
    /// </summary>
    public static IServiceCollection AddRequestValidation<TRequest, TResponse>(
        this IServiceCollection services, Operations operation) where TRequest : IRequest<TResponse> {
        services.TryAddKeyedScoped<IRequestPipelineAdvisor<TRequest, TResponse>>(
            RequestPipelineStages.Validation, (_, _) => new RequestValidationPipelineAdvisor<TRequest, TResponse>(operation));
        services.TryAddEnumerable(ServiceDescriptor.Scoped(typeof(IValidationAdvisor<>), typeof(AdviceValidationErrors<>)));
        return services;
    }

    /// <summary>
    ///     Installs <see cref="StreamValidationPipelineAdvisor{TRequest,TItem}" /> and
    ///     <see cref="AdviceValidationErrors{T}" /> for <typeparamref name="TRequest" />.
    /// </summary>
    public static IServiceCollection AddStreamValidation<TRequest, TItem>(
        this IServiceCollection services, Operations operation) where TRequest : IStreamRequest<TItem> {
        services.TryAddKeyedScoped<IStreamPipelineAdvisor<TRequest, TItem>>(
            RequestPipelineStages.Validation, (_, _) => new StreamValidationPipelineAdvisor<TRequest, TItem>(operation));
        services.TryAddEnumerable(ServiceDescriptor.Scoped(typeof(IValidationAdvisor<>), typeof(AdviceValidationErrors<>)));
        return services;
    }
}
