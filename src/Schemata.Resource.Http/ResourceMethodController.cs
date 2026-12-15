using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Schemata.Abstractions.Entities;
using Schemata.Messaging.Skeleton;
using Schemata.Common;
using Schemata.Resource.Skeleton.Commands;
using Schemata.Resource.Http.Runtime;
using HttpResourceIdentifiers = Schemata.Resource.Http.Runtime.ResourceIdentifiers;

namespace Schemata.Resource.Http;

/// <summary>
///     Generic controller exposing an AIP-136 custom method as a
///     <c>POST {collection}/{name}:{verb}</c> or <c>POST {collection}:{verb}</c> endpoint.
///     The route convention supplies the verb and the controller sends the request through the
///     resource and dispatcher pipelines.
/// </summary>
[ApiController]
[Route("~/Resource")]
public class ResourceMethodController<TEntity, TRequest, TResponse> : ControllerBase
    where TEntity : class, ICanonicalName
    where TRequest : class, IRequest<TResponse>, IRequestPrincipal
    where TResponse : class, ICanonicalName
{

    /// <summary>
    ///     Dispatches the custom-method request envelope.
    /// </summary>
    protected readonly IRequestDispatcher Dispatcher;

    /// <summary>Initializes the controller with its request dispatcher and JSON options.</summary>
    public ResourceMethodController(
        IRequestDispatcher              dispatcher,
        IOptions<JsonSerializerOptions> json
    ) {
        Dispatcher  = dispatcher;
        JsonOptions = json.Value;
    }

    /// <summary>
    ///     Gets the JSON serializer options used for controller responses.
    /// </summary>
    protected JsonSerializerOptions JsonOptions { get; }

    /// <summary>
    ///     Invokes the AIP-136 custom method by dispatching a
    ///     <see cref="ResourceMethodRequest{TEntity,TRequest,TResponse}" /> through <see cref="Dispatcher" />.
    /// </summary>
    /// <param name="name">Optional resource-relative name segment; <see langword="null" /> for collection-scoped verbs.</param>
    /// <param name="request">The request DTO.</param>
    /// <param name="ct">A cancellation token.</param>
    [HttpPost]
    public virtual async Task<IActionResult> InvokeAsync(
        [FromRoute] string?  name,
        [FromBody]  TRequest request,
        CancellationToken    ct = default
    ) {
        // The convention binds one action per verb and tags each with its verb, so a handler shared
        // across verbs dispatches to the one whose route the request matched.
        var verb = HttpContext.GetEndpoint()?.Metadata.GetMetadata<ResourceMethodVerbMetadata>()?.Verb;
        if (verb is null) {
            throw new InvalidOperationException(
                $"No resource-method verb is bound to the matched route for request '{typeof(TRequest).FullName}'."
            );
        }

        var fullName = string.IsNullOrEmpty(name) ? null : BuildFullName(name);

        var response = await Dispatcher.SendAsync<ResourceMethodRequest<TEntity, TRequest, TResponse>, TResponse>(
            new(verb, fullName, request, HttpContext.User), ct);
        if (response is null) {
            // The handler reported no written resource; an absent response carries that
            // disposition instead of an empty body.
            return NoContent();
        }

        return new JsonResult(response, JsonOptions);
    }

    private string BuildFullName(string name) {
        return HttpResourceIdentifiers.BuildFullName(ResourceNameDescriptor.ForType<TEntity>(), HttpContext.Request.RouteValues, name);
    }
}
