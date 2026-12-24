using Microsoft.AspNetCore.Mvc.Controllers;

namespace PaymentModule.Api.Security;

internal static class S2SEndpoints
{
    internal static bool RequiresS2S(HttpContext context)
    {
        var endpoint = context.GetEndpoint();

        return endpoint?.Metadata.GetMetadata<ControllerActionDescriptor>() is not null
            && endpoint.Metadata.GetMetadata<ProviderWebhookAttribute>() is null;
    }
}
