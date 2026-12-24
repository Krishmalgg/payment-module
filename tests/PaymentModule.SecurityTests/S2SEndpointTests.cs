using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using PaymentModule.Api.Controllers.V1;
using PaymentModule.Api.Security;

namespace PaymentModule.SecurityTests;

public class S2SEndpointTests
{
    [Fact]
    public async Task Only_provider_callbacks_are_exempt_among_controller_actions()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ApplicationName = typeof(PaymentsController).Assembly.GetName().Name
        });
        builder.Services.AddControllers();
        builder.Services.AddApiVersioning().AddMvc();

        await using var app = builder.Build();
        app.MapControllers();

        var endpoints = ((IEndpointRouteBuilder)app).DataSources
            .SelectMany(source => source.Endpoints)
            .Where(endpoint => endpoint.Metadata.GetMetadata<ControllerActionDescriptor>() is not null)
            .ToList();

        Assert.Contains(endpoints, endpoint => endpoint.Metadata.GetMetadata<ControllerActionDescriptor>()!
            .ControllerTypeInfo.AsType() == typeof(PaymentsController));
        Assert.Contains(endpoints, endpoint => endpoint.Metadata.GetMetadata<ControllerActionDescriptor>()!
            .ControllerTypeInfo.AsType() == typeof(GatewayOperationsController));

        var exemptActions = new List<string>();
        foreach (var endpoint in endpoints)
        {
            var context = new DefaultHttpContext();
            context.SetEndpoint(endpoint);

            if (!S2SEndpoints.RequiresS2S(context))
            {
                var action = endpoint.Metadata.GetMetadata<ControllerActionDescriptor>()!;
                exemptActions.Add($"{action.ControllerName}.{action.ActionName}");
            }
        }

        Assert.Equal(
            ["Webhooks.CardSetupNotification", "Webhooks.InstantPaymentNotification", "Webhooks.Notification"],
            exemptActions.Order(StringComparer.Ordinal));
    }
}
