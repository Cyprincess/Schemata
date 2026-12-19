using System;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Resource;
using Schemata.Common;
using Schemata.Messaging.Skeleton;
using Schemata.Resource.Skeleton.Commands;
using HttpResourceIdentifiers = Schemata.Resource.Http.Runtime.ResourceIdentifiers;

namespace Schemata.Resource.Http;

/// <summary>
///     Generic REST controller that exposes CRUD endpoints for a resource per
///     <seealso href="https://google.aip.dev/127">AIP-127</seealso>, delegating to
///     registered request handlers.
/// </summary>
[ApiController]
[Route("~/Resource")]
public class ResourceController<TEntity, TRequest, TDetail, TSummary> : ControllerBase
    where TEntity : class, ICanonicalName
    where TRequest : class, ICanonicalName
    where TDetail : class, ICanonicalName
    where TSummary : class, ICanonicalName
{
    /// <summary>
    ///     Resolves request handlers for this controller.
    /// </summary>
    protected readonly IServiceProvider Services;

    /// <summary>
    ///     Initializes a new instance with the scoped service provider and JSON serializer options.
    /// </summary>
    /// <param name="services">The scoped service provider used to resolve request handlers.</param>
    /// <param name="json">The host's <see cref="JsonSerializerOptions" />.</param>
    public ResourceController(
        IServiceProvider                 services,
        IOptions<JsonSerializerOptions> json
    ) {
        Services    = services;
        JsonOptions = json.Value;
    }

    /// <summary>
    ///     Gets the JSON serializer options used for controller responses.
    /// </summary>
    protected JsonSerializerOptions JsonOptions { get; }

    private string BuildFullName(string name) {
        return HttpResourceIdentifiers.BuildFullName(ResourceNameDescriptor.ForType<TEntity>(), HttpContext.Request.RouteValues, name);
    }

    /// <summary>
    ///     Lists resources per <seealso href="https://google.aip.dev/132">AIP-132</seealso>.
    /// </summary>
    /// <param name="request">The <see cref="ListRequest" />.</param>
    [HttpGet]
    public virtual async Task<IActionResult> ListAsync([FromQuery] ListRequest request) {
        request.Parent = ResourceNameDescriptor.ForType<TEntity>().ResolveParent(HttpContext.Request.RouteValues);

        var dispatcher = Services.GetRequiredService<IRequestDispatcher>();
        var result = await dispatcher.SendAsync<ListResourceQueryRequest<TEntity, TSummary>, ListResultBase<TEntity, TSummary>>(
            new(request, HttpContext.User), HttpContext.RequestAborted);

        return new JsonResult(result, JsonOptions);
    }

    /// <summary>
    ///     Gets a single resource by name per <seealso href="https://google.aip.dev/131">AIP-131</seealso>.
    /// </summary>
    /// <param name="name">The resource's relative name segment.</param>
    [HttpGet("{name}")]
    public virtual async Task<IActionResult> GetAsync(string name) {
        var request = new GetRequest {
            CanonicalName = BuildFullName(name),
        };

        var dispatcher = Services.GetRequiredService<IRequestDispatcher>();
        var result = await dispatcher.SendAsync<GetResourceQueryRequest<TEntity, TDetail>, GetResultBase<TDetail>>(
            new(request, HttpContext.User), HttpContext.RequestAborted);

        return new JsonResult(result.Detail, JsonOptions);
    }

    /// <summary>
    ///     Creates a new resource per <seealso href="https://google.aip.dev/133">AIP-133</seealso>.
    /// </summary>
    /// <param name="request">The request DTO.</param>
    [HttpPost]
    public virtual async Task<IActionResult> CreateAsync([FromBody] TRequest request) {
        ResourceNameDescriptor.ForType<TEntity>().SetParentFromRouteValues(request, HttpContext.Request.RouteValues);

        var dispatcher = Services.GetRequiredService<IRequestDispatcher>();
        var result = await dispatcher.SendAsync<CreateResourceRequest<TEntity, TRequest, TDetail>, CreateResultBase<TDetail>>(
            new(request, HttpContext.User), HttpContext.RequestAborted);
        if (result.Detail is null) {
            // The mutation was handled without a write; an empty response reports that
            // outcome instead of a created resource.
            return NoContent();
        }

        if (request is IValidation { ValidateOnly: true }) {
            return new JsonResult(result.Detail, JsonOptions);
        }

        HttpContext.Response.Headers.Location = Url.Action("Get", new { name = result.Detail.Name });

        return new JsonResult(result.Detail, JsonOptions) { StatusCode = StatusCodes.Status201Created };
    }

    /// <summary>
    ///     Updates an existing resource per <seealso href="https://google.aip.dev/134">AIP-134</seealso>.
    ///     Reads the freshness ETag from query string or <c>If-Match</c> header when the request does not carry one.
    /// </summary>
    /// <param name="name">The resource's relative name segment.</param>
    /// <param name="request">The request DTO.</param>
    [HttpPatch("{name}")]
    public virtual async Task<IActionResult> UpdateAsync(string name, [FromBody] TRequest request) {
        if (request is IFreshness freshness && string.IsNullOrWhiteSpace(freshness.EntityTag)) {
            var tag = HttpContext.Request.Query[ResourceWireNameRules.EntityTag].ToString();
            if (string.IsNullOrWhiteSpace(tag)) {
                tag = HttpContext.Request.Headers.IfMatch.ToString();
            }

            if (!string.IsNullOrWhiteSpace(tag)) {
                freshness.EntityTag = tag;
            }
        }

        var dispatcher = Services.GetRequiredService<IRequestDispatcher>();
        var result = await dispatcher.SendAsync<UpdateResourceRequest<TEntity, TRequest, TDetail>, UpdateResultBase<TDetail>>(
            new(BuildFullName(name), request, HttpContext.User), HttpContext.RequestAborted);

        if (result.Detail is null) {
            return NoContent();
        }

        return new JsonResult(result.Detail, JsonOptions);
    }

    /// <summary>
    ///     Deletes a resource per <seealso href="https://google.aip.dev/135">AIP-135</seealso>.
    ///     Falls back to the <c>If-Match</c> header for the freshness tag when <paramref name="etag" /> is empty.
    ///     A soft delete responds 200 with the updated resource
    ///     per <seealso href="https://google.aip.dev/164">AIP-164</seealso>; a hard delete responds 204.
    /// </summary>
    /// <param name="name">The resource's relative name segment.</param>
    /// <param name="etag">Optional ETag for freshness validation.</param>
    /// <param name="allowMissing">Whether a missing resource returns an empty successful response.</param>
    [HttpDelete("{name}")]
    public virtual async Task<IActionResult> DeleteAsync(
        string              name,
        [FromQuery] string? etag                                 = null,
        [FromQuery(Name = "allow_missing")] bool allowMissing = false
    ) {
        var tag = etag;
        if (string.IsNullOrWhiteSpace(tag)) {
            tag = HttpContext.Request.Headers.IfMatch.ToString();
        }

        var dispatcher = Services.GetRequiredService<IRequestDispatcher>();
        var result = await dispatcher.SendAsync<DeleteResourceRequest<TEntity, TDetail>, DeleteResultBase<TDetail>>(
            new(BuildFullName(name), tag, HttpContext.User, allowMissing), HttpContext.RequestAborted);

        if (result.Detail is not null) {
            return new JsonResult(result.Detail, JsonOptions);
        }

        return NoContent();
    }
}
