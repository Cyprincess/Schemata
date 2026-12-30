# Validation

Add server-side validation to the Student create and update endpoints. Start with
[Object mapping](object-mapping.md), where `StudentRequest` separates input from the stored
entity and exposes `UpdateMask` and `ValidateOnly`.

## Add the validator

`Schemata.Application.Complex.Targets` already includes `Schemata.Validation.FluentValidation`.
If you assembled the host from individual packages, add the integration package first:

```shell
dotnet add package --prerelease Schemata.Validation.FluentValidation
```

Create `StudentRequestValidator.cs`. Require both fields for creation. On update, validate the
fields that the request writes: an explicit mask is authoritative, `*` selects all fields, and
an omitted mask merges populated input.

```csharp
using System;
using FluentValidation;
using Schemata.Abstractions.Entities;
using Schemata.Common;

public sealed class StudentRequestValidator : AbstractValidator<StudentRequest>
{
    public StudentRequestValidator()
    {
        RuleFor(x => x.FullName)
            .NotEmpty()
            .MaximumLength(100)
            .When((request, context) => WritesField(
                request, (Operations)context.RootContextData[nameof(Operations)],
                nameof(Student.FullName), !string.IsNullOrWhiteSpace(request.FullName)));

        RuleFor(x => x.Age)
            .NotNull()
            .InclusiveBetween(1, 150)
            .When((request, context) => WritesField(
                request, (Operations)context.RootContextData[nameof(Operations)],
                nameof(Student.Age), request.Age.HasValue));
    }

    private static bool WritesField(StudentRequest request, Operations operation, string property, bool populated)
    {
        if (operation == Operations.Create) return true;
        if (request.UpdateMask is not { } mask) return populated;
        if (mask.Trim() == "*") return true;

        foreach (var path in mask.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)) {
            if (ResourceWireNameRules.ResolveClrName(typeof(Student), path) == property) return true;
        }

        return false;
    }
}
```

The validation advisor passes the operation through `RootContextData`. The mask helper is specific to
this flat resource. It uses the framework's member-name resolver, but the update handler still
owns mask parsing and rejects invalid paths.

## Register the validator

Inside the existing `UseSchemata` callback in `Program.cs`, add
`schema.Services.AddValidator<StudentRequestValidator>();`. The extension is in
`Microsoft.Extensions.DependencyInjection`, already imported by Getting started's `Program.cs`.
The resource pipeline validates the request DTO before mapping it onto the entity.

## Verify

Run the host on the same address as [Getting started](getting-started.md#verify):

```shell
dotnet run --no-launch-profile -- --urls http://localhost:5000
```

Send an invalid create request and then a valid dry run:

```shell
curl -i http://localhost:5000/v1/students \
  -H 'Content-Type: application/json' \
  -d '{"full_name":"","age":200}'

curl -i http://localhost:5000/v1/students \
  -H 'Content-Type: application/json' \
  -d '{"full_name":"Dry run student","age":20,"validate_only":true}'

curl http://localhost:5000/v1/students
```

The first request returns HTTP 422 with `error.status` set to `INVALID_ARGUMENT`. Look for
`ErrorInfo` with reason `VALIDATION_FAILED` and domain `schemata.validation`, and `BadRequest`
with `field_violations` for `full_name` (`NOT_EMPTY`) and `age` (`INCLUSIVE_BETWEEN`). The second
request returns HTTP 200 with the preview detail and no `Location` header. The list does not contain
a row created by that dry run. Omit `validate_only` to create the student and receive HTTP 201 with
the resource's `Location`.

For an existing row, repeat the update example from [Object mapping](object-mapping.md#verify).
An `age`-only mask leaves `full_name` untouched; a mask that selects `full_name` rejects a null
or empty value.

## Next steps

- [Identity](identity.md) adds sign-in and registration; those requests can also have validators.
- [Validation reference](../documents/validation.md#selected-dispatched-requests) covers selecting
  validation on a command, query or stream independently of resource endpoints.

## See also

- [Validation reference](../documents/validation.md) covers advisor order and dry-run limits.
- [Error model](../documents/core/error-model.md) describes structured details on HTTP and gRPC.
