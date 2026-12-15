# gRPC Transport

Expose the Student resource over gRPC alongside the HTTP endpoint from [Getting Started](getting-started.md). If you followed [Authorization](authorization.md), retain its security configuration. Install [grpcurl](https://github.com/fullstorydev/grpcurl#installation) to discover and call the service.

## Add the package

`Schemata.Application.Complex.Targets` includes `Schemata.Resource.Grpc`. If composing packages by hand, add the adapter:

```shell
dotnet add package --prerelease Schemata.Resource.Grpc
```

## Enable gRPC

Inside the existing `UseSchemata` callback, add `MapGrpc()` alongside `MapHttp()` before registering the resource. Keep any options already configured on that builder:

```csharp
using Microsoft.AspNetCore.Builder;

// Inside the existing UseSchemata callback:
schema.UseResource()
      .MapHttp()
      .MapGrpc()
      .Use<Student, StudentRequest, StudentDetail, StudentSummary>();
```

This registration uses the four canonical-name types from [Object Mapping](object-mapping.md). On the single-type Getting Started branch, keep `.Use<Student>()` as the last call. If you previously supplied an explicit endpoint selector on `Use`, remove the HTTP-only restriction or select both transports.

## Add a local HTTP/2 listener

Merge these endpoints into `appsettings.Development.json` to keep the HTTP tutorial endpoint and add a separate plaintext HTTP/2 endpoint for gRPC:

```json
{
  "Kestrel": {
    "Endpoints": {
      "Http": { "Url": "http://localhost:5000", "Protocols": "Http1" },
      "Grpc": { "Url": "http://localhost:5002", "Protocols": "Http2" }
    }
  }
}
```

Start the app with `dotnet run` in the Development environment. Use TLS for a deployed endpoint and omit `-plaintext` when calling it.

## Verify

The generated resource RPCs run the same handlers as HTTP. Discover the service's name and message fields through reflection, then invoke its List method:

```shell
grpcurl -plaintext localhost:5002 list
grpcurl -plaintext localhost:5002 describe StudentService
grpcurl -plaintext -d '{}' localhost:5002 StudentService/ListStudents
```

`StudentService` is unqualified for the guide's global-namespace `Student`. If you assigned a namespace or resource package, use the qualified name from `list`. Instance RPC requests use the full canonical `name`, not the final path segment. To call `GetStudent`, send `name` from a listed item in the JSON request passed to `grpcurl`; it encodes that input using the reflected protobuf message rather than sending HTTP JSON to the Resource controller.

## Next steps

- [Access control](access-control.md) applies permissions to the operations behind both transports.
- [Event bus](event-bus.md) shows how to publish events from a handler.

## See also

- [gRPC transport reference](../documents/resource/grpc-transport.md) for RPCs, descriptors and status trailers.
- [Security](../documents/security.md) for authorization metadata and pipeline behavior.
