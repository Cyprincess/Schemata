using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Schemata.Scim.Models;
using Schemata.Scim.Services;
using Schemata.Security.Skeleton;

namespace Schemata.Scim.Controllers;

/// <summary>Serves explicitly registered resource handlers through the shared SCIM HTTP grammar.</summary>
[ApiController]
[Route("~" + ScimConstants.BasePath + "/{resourceEndpoint:scimResource}")]
public sealed class ScimResourceController(
    IEnumerable<IScimResourceHandler> handlers,
    IOptions<ScimServiceProviderOptions> options,
    IScimProvisioningAuthorizer? authorizer = null,
    ScimAuthenticationPolicy? authentication = null,
    ScimAuthorizationPolicy? authorization = null,
    IPermissionMatcher? matcher = null
) : ScimControllerBase
{
    [HttpGet("{id}")]
    public Task<IActionResult> Get(string resourceEndpoint, string id) {
        return ResolveEndpoint(resourceEndpoint, async handler => {
            var projection = QueryProjection(handler);
            var resource = await handler.GetAsync(id, User, HttpContext.RequestAborted);
            return resource is null ? NotFoundResource(id) : ResourceResult(handler, resource, id, projection);
        });
    }

    [HttpGet]
    public Task<IActionResult> List(string resourceEndpoint) {
        return ResolveEndpoint(resourceEndpoint, handler => {
            var query = Request.Query;
            var request = new ScimSearchRequest {
                Attributes = QueryAttributes("attributes"),
                ExcludedAttributes = QueryAttributes("excludedAttributes"),
                Filter = query["filter"].FirstOrDefault(),
                SortBy = query["sortBy"].FirstOrDefault(),
                SortOrder = query["sortOrder"].FirstOrDefault(),
                StartIndex = QueryInteger("startIndex", 1),
                Count = QueryInteger("count", options.Value.DefaultPageSize),
            };
            return Search(handler, request);
        });
    }

    [HttpPost(".search")]
    public Task<IActionResult> Search(string resourceEndpoint, JsonObject body) {
        return ResolveEndpoint(resourceEndpoint, handler => {
            RequireSchemas(body, ScimConstants.SearchRequestSchema);
            var request = ReadDocument<ScimSearchRequest>(body);
            if (!ScimJson.TryGet(body, "count", out _)) {
                request.Count = options.Value.DefaultPageSize;
            }
            return Search(handler, request);
        });
    }

    [HttpPost]
    public Task<IActionResult> Create(string resourceEndpoint, JsonObject body) {
        return ResolveEndpoint(resourceEndpoint, async handler => {
            handler.ValidateInput(body);
            RequireSchemas(body, handler.ResourceType.Schema, handler.ResourceType.SchemaExtensions);
            var input = ScimProjection.SanitizeInput(body, handler.Schemas);
            var projection = QueryProjection(handler);
            var resource = await handler.CreateAsync(input, User, HttpContext.RequestAborted);
            return ResourceResult(handler, resource, resource.Id, projection, StatusCodes.Status201Created);
        }, "create");
    }

    [HttpPut("{id}")]
    public Task<IActionResult> Replace(string resourceEndpoint, string id, JsonObject body) {
        return ResolveEndpoint(resourceEndpoint, async handler => {
            handler.ValidateInput(body);
            RequireSchemas(body, handler.ResourceType.Schema, handler.ResourceType.SchemaExtensions);
            var input = ScimProjection.SanitizeInput(body, handler.Schemas);
            var projection = QueryProjection(handler);
            var resource = await handler.ReplaceAsync(id, input, User, HttpContext.RequestAborted);
            return resource is null ? NotFoundResource(id) : ResourceResult(handler, resource, id, projection);
        }, "replace");
    }

    [HttpPatch("{id}")]
    public Task<IActionResult> Patch(string resourceEndpoint, string id, JsonObject body) {
        return ResolveEndpoint(resourceEndpoint, async handler => {
            RequireSchemas(body, ScimConstants.PatchOpSchema);
            var patch = ReadDocument<ScimPatchDocument>(body);
            if (patch.Operations is null || patch.Operations.Any(operation => operation is null)) {
                throw new ScimProtocolException(400, ScimConstants.InvalidSyntax, "Operations must be an array of PATCH operations.");
            }
            if (patch.Operations.Count > options.Value.MaxPatchOperations) {
                throw new ScimProtocolException(400, ScimConstants.InvalidValue, "The PATCH request exceeds the operation limit.");
            }

            var projection = QueryProjection(handler);
            var resource = await handler.PatchAsync(id, patch, User, HttpContext.RequestAborted);
            return resource is null ? NotFoundResource(id) : ResourceResult(handler, resource, id, projection);
        }, "patch");
    }

    [HttpDelete("{id}")]
    public Task<IActionResult> Delete(string resourceEndpoint, string id) {
        return ResolveEndpoint(resourceEndpoint, async handler =>
            await handler.DeleteAsync(id, User, HttpContext.RequestAborted) ? NoContent() : NotFoundResource(id), "delete");
    }

    [HttpPost("~" + ScimConstants.BasePath + "/.search")]
    public IActionResult RootSearch() {
        return Error(StatusCodes.Status501NotImplemented, detail: "Cross-resource search is not supported.");
    }

    [HttpPost("~" + ScimConstants.BasePath + "/Bulk")]
    public IActionResult Bulk() {
        return Error(StatusCodes.Status501NotImplemented, detail: "Bulk operations are not supported.");
    }

    [AcceptVerbs("GET", "POST", "PUT", "PATCH", "DELETE", Route = "~" + ScimConstants.BasePath + "/Me")]
    public IActionResult Me() {
        return Error(StatusCodes.Status501NotImplemented, detail: "The /Me alias is not supported.");
    }

    private async Task<IActionResult> Search(IScimResourceHandler handler, ScimSearchRequest request) {
        if (!string.IsNullOrEmpty(request.SortBy)) {
            return Error(StatusCodes.Status501NotImplemented, detail: "Sorting is not supported.");
        }

        if (request.Filter is { } filter) {
            request.FilterExpression = ScimFilterParser.Parse(
                filter,
                options.Value.MaxFilterLength,
                options.Value.MaxFilterDepth,
                options.Value.MaxFilterNodes,
                handler.Schemas);
        }

        request.StartIndex = Math.Max(1, request.StartIndex);
        request.Count = Math.Min(options.Value.MaxPageSize, Math.Max(0, request.Count));
        var projection = ScimProjection.Resolve(handler.Schemas, request.Attributes, request.ExcludedAttributes);
        var result = await handler.SearchAsync(request, User, HttpContext.RequestAborted);
        var resources = result.Resources.Select(resource => Project(handler, resource, projection, resource.Id)).ToList();
        var response = new ListResponse<JsonObject> {
            TotalResults = result.TotalResults,
            StartIndex = request.StartIndex,
            ItemsPerPage = resources.Count,
            Resources = resources,
        };
        return Scim(response);
    }

    private ScimProjection.Selection QueryProjection(IScimResourceHandler handler) {
        return ScimProjection.Resolve(handler.Schemas, QueryAttributes("attributes"), QueryAttributes("excludedAttributes"));
    }

    private IActionResult ResourceResult(
        IScimResourceHandler handler, ScimResource resource, string? id, ScimProjection.Selection projection,
        int status = StatusCodes.Status200OK
    ) {
        var projected = Project(handler, resource, projection, id);
        var location = ScimResults.Location(Request, handler.ResourceType.Endpoint.Trim('/'), id, options.Value.BasePath);
        Response.Headers["Content-Location"] = location;
        if (status == StatusCodes.Status201Created) {
            Response.Headers.Location = location;
        }

        return new JsonResult(projected, ScimJson.Options) { StatusCode = status, ContentType = ScimConstants.MediaType };
    }

    private JsonObject Project(
        IScimResourceHandler handler,
        ScimResource resource,
        ScimProjection.Selection projection,
        string? id
    ) {
        var result = ScimJson.ToJsonObject(resource);
        id ??= result["id"]?.GetValue<string>();
        var meta = result["meta"] as JsonObject ?? new JsonObject();
        result["meta"] = meta;
        meta["resourceType"] = handler.ResourceType.Name;
        meta.Remove("version");
        meta["location"] = ScimResults.Location(Request, handler.ResourceType.Endpoint.Trim('/'), id, options.Value.BasePath);
        return ScimProjection.Apply(result, handler.Schemas, projection);
    }

    private async Task<IActionResult> ResolveEndpoint(
        string resourceEndpoint,
        Func<IScimResourceHandler, Task<IActionResult>> action,
        string? writeOperation = null
    ) {
        if (handlers.FirstOrDefault(handler => MatchesEndpoint(handler, resourceEndpoint)) is not { } handler) {
            return NotFoundResource(resourceEndpoint);
        }

        if (authentication is not null) {
            if (!string.IsNullOrWhiteSpace(authentication.Scheme)) {
                var result = await HttpContext.AuthenticateAsync(authentication.Scheme);
                if (!result.Succeeded || result.Principal?.Identity?.IsAuthenticated != true) {
                    return await ChallengeScimAsync(authentication.Scheme);
                }

                HttpContext.User = result.Principal;
            } else if (!Authenticated()) {
                var schemes = HttpContext.RequestServices.GetService<IAuthenticationSchemeProvider>();
                var challenge = schemes is null ? null : await schemes.GetDefaultChallengeSchemeAsync();
                return await ChallengeScimAsync(challenge?.Name);
            }
        }

        if (authorization is not null && writeOperation is not null && !await CanWrite(handler, writeOperation)) {
            return Error(StatusCodes.Status403Forbidden, detail: "The provisioning write is not permitted.");
        }

        return await action(handler);
    }

    internal static bool MatchesEndpoint(IScimResourceHandler handler, string? endpoint) {
        return string.Equals(handler.ResourceType.Endpoint.Trim('/'), endpoint, StringComparison.OrdinalIgnoreCase);
    }

    private bool Authenticated() => User.Identity?.IsAuthenticated == true;

    private async Task<bool> CanWrite(IScimResourceHandler handler, string operation) {
        if (authorizer is not null) {
            return await authorizer.CanWriteAsync(User, handler.ResourceType.Name, operation, HttpContext.RequestAborted);
        }

        if (matcher is not null) {
            return Authenticated() && matcher.IsMatch(User, $"scim.{handler.ResourceType.Name.ToLowerInvariant()}.{operation}");
        }

        return false;
    }

    private async Task<IActionResult> ChallengeScimAsync(string? scheme) {
        if (scheme is not null) {
            await HttpContext.ChallengeAsync(scheme);
            if (Response.HasStarted) {
                return new EmptyResult();
            }
            Response.Headers.Remove("Location");
        }
        return Error(StatusCodes.Status401Unauthorized, detail: "Authentication is required for SCIM resources.");
    }

    private IActionResult NotFoundResource(string id) {
        return Error(StatusCodes.Status404NotFound, detail: $"The SCIM resource '{id}' was not found.");
    }

    private string[] QueryAttributes(string name) {
        return Request.Query[name].SelectMany(value => (value ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                       .Where(value => value.Length > 0)
                       .ToArray();
    }

    private int QueryInteger(string name, int fallback) {
        var value = Request.Query[name].FirstOrDefault();
        if (string.IsNullOrEmpty(value)) {
            return fallback;
        }

        if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var result)) {
            throw new ScimProtocolException(400, ScimConstants.InvalidValue, $"The {name} query parameter must be an integer.");
        }

        return result;
    }

    private static T ReadDocument<T>(JsonObject body) where T : class {
        try {
            return JsonSerializer.Deserialize<T>(body, ScimJson.Options)
                ?? throw new ScimProtocolException(400, ScimConstants.InvalidSyntax, "A SCIM request body is required.");
        } catch (JsonException) {
            throw new ScimProtocolException(400, ScimConstants.InvalidSyntax, "The SCIM request document is invalid.");
        }
    }

    private static void RequireSchemas(JsonObject body, string schema, IReadOnlyList<ScimSchemaExtension>? extensions = null) {
        if (!ScimJson.TryGet(body, "schemas", out var node) || node is not JsonArray schemas) {
            throw new ScimProtocolException(400, ScimConstants.InvalidSyntax, "A SCIM schemas array is required.");
        }

        var supplied = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in schemas) {
            if (item is not JsonValue value || !value.TryGetValue<string>(out var uri) || string.IsNullOrEmpty(uri)
                || !supplied.Add(uri)) {
                throw new ScimProtocolException(400, ScimConstants.InvalidSyntax, "SCIM schema identifiers must be unique nonempty strings.");
            }
        }

        if (!supplied.Contains(schema) || extensions?.Any(extension => extension.Required && !supplied.Contains(extension.Schema)) == true) {
            throw new ScimProtocolException(400, ScimConstants.InvalidSyntax, "The request is missing a required SCIM schema.");
        }
    }
}

internal sealed class ScimResourceRouteConstraint : IRouteConstraint
{
    public bool Match(
        HttpContext? httpContext,
        IRouter? route,
        string routeKey,
        RouteValueDictionary values,
        RouteDirection routeDirection
    ) {
        if (httpContext is null || !values.TryGetValue(routeKey, out var value)) {
            return false;
        }

        return httpContext.RequestServices.GetServices<IScimResourceHandler>()
            .Any(handler => ScimResourceController.MatchesEndpoint(handler, value as string ?? value?.ToString()));
    }
}
