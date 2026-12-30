using System.Text.Json;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Mvc.ModelBinding.Metadata;
using Schemata.Abstractions.Resource;

namespace Schemata.Resource.Http;

internal sealed class ListRequestBindingMetadataProvider : IBindingMetadataProvider
{
    public void CreateBindingMetadata(BindingMetadataProviderContext context) {
        if (context.Key.MetadataKind != ModelMetadataKind.Property
         || context.Key.ContainerType is not { } container
         || context.Key.Name is not { } name
         || !typeof(ListRequest).IsAssignableFrom(container)) {
            return;
        }

        context.BindingMetadata.BindingSource = BindingSource.Query;
        context.BindingMetadata.BinderModelName = JsonNamingPolicy.SnakeCaseLower.ConvertName(name);
    }
}
