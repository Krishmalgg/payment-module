using AspNetCoreRateLimit;
using FluentValidation;
using HealthChecks.UI.Client;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.EntityFrameworkCore;
using PaymentModule.Api.HealthChecks;
using PaymentModule.Api.Middleware;
using PaymentModule.Api.Security;
using PaymentModule.Application.Common.Behaviors;
using PaymentModule.Application.Common.Interfaces;
using PaymentModule.Application.Features.Payments.Commands.CreatePaymentIntent;
using PaymentModule.Domain.Ports;
using PaymentModule.Infrastructure.BackgroundServices;
using PaymentModule.Infrastructure.Gateways.Adapters;
using PaymentModule.Infrastructure.Persistence.DbContext;
using PaymentModule.Infrastructure.Security;
using PaymentModule.Infrastructure.Services;
using Serilog;
using Polly;

// Load local settings before ASP.NET binds configuration. Injected environment variables take precedence.
DotNetEnv.Env.NoClobber().Load();

var builder = WebApplication.CreateBuilder(args);

// Feature flag — read early so it can drive both service registration and middleware pipeline
var isNewS2s = builder.Configuration.GetValue<bool>("Security:IsNewS2sValidation");
Console.WriteLine($"[Config] IsNewS2sValidation = {isNewS2s}");

// Serilog Configuration
builder.Host.UseSerilog((context, config) =>
{
    config
        .ReadFrom.Configuration(context.Configuration)
        .Enrich.FromLogContext()
        .WriteTo.Console()
        .WriteTo.File("logs/payment-module-.log", rollingInterval: RollingInterval.Day);
});

// Database Configuration
var connectionString = builder.Configuration.GetConnectionString("DefaultConnection");
if (string.IsNullOrWhiteSpace(connectionString))
{
    throw new InvalidOperationException("Set ConnectionStrings:DefaultConnection to the payment PostgreSQL database.");
}

builder.Services.AddDbContext<SecureDbContext>(options =>
    options.UseNpgsql(connectionString));
builder.Services.AddScoped<IApplicationDbContext>(provider => provider.GetRequiredService<SecureDbContext>());

// MediatR Configuration
builder.Services.AddMediatR(cfg => {
    cfg.RegisterServicesFromAssembly(typeof(CreatePaymentIntentCommand).Assembly);
    cfg.AddOpenBehavior(typeof(ValidationBehavior<,>));
});

// FluentValidation
builder.Services.AddValidatorsFromAssemblyContaining<CreatePaymentIntentValidator>();

// Rate Limiting Configuration
builder.Services.AddMemoryCache();
builder.Services.Configure<IpRateLimitOptions>(builder.Configuration.GetSection("IpRateLimiting"));
builder.Services.Configure<ClientRateLimitOptions>(builder.Configuration.GetSection("ClientRateLimiting"));

// Bind S2S Options
builder.Services.Configure<S2SSecurityOptions>(options =>
{
    // Load from appsettings/config first
    var section = builder.Configuration.GetSection("Security");
    options.ApiKeys = section.GetSection("ApiKeys").Get<string[]>() ?? [];
    options.HmacSecrets = section.GetSection("HmacSecrets").Get<string[]>() ?? [];

    // Override with .env if keys exist (supports NEW + OLD key rotation)
    var (envKeys, envSecrets) = LoadS2SKeysFromEnv();
    if (envKeys.Length > 0) options.ApiKeys = envKeys;
    if (envSecrets.Length > 0) options.HmacSecrets = envSecrets;
});

builder.Services.AddInMemoryRateLimiting();
builder.Services.AddSingleton<IRateLimitConfiguration, PaymentModule.Api.Configuration.PaymentRateLimitConfiguration>();

// CORS Configuration
var allowedOrigins = builder.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>() 
    ?? new[] { "http://localhost:3000" };
builder.Services.AddCors(options =>
{
    options.AddPolicy("AllowedOrigins", policy =>
    {
        policy.WithOrigins(allowedOrigins)
              .AllowAnyHeader()
              .AllowAnyMethod()
              .AllowCredentials();
    });
});

// Payment Gateway Configuration
// Resilience Configuration
builder.Services.AddResiliencePipeline("payment-gateway", builder =>
{
    builder.AddPipeline(PaymentModule.Infrastructure.Configuration.ResiliencePolicies.CreatePaymentGatewayPipeline());
});

// Webhook configuration
builder.Services.Configure<PaymentModule.Infrastructure.Configuration.WebhookOptions>(options =>
{
    builder.Configuration.GetSection("Webhooks").Bind(options);

    // Override with .env if keys exist (supports NEW + OLD key rotation)
    var (envKeys, envSecrets) = LoadS2SKeysFromEnv();
    if (envKeys.Length > 0) options.ApiKeys = envKeys.ToList();
    if (envSecrets.Length > 0) options.HmacSecrets = envSecrets.ToList();
});
builder.Services.AddHttpClient(); // Required by gateway adapters that call provider APIs

// Outbox Processing Configuration
builder.Services.Configure<PaymentModule.Infrastructure.Configuration.OutboxProcessingOptions>(
    builder.Configuration.GetSection("OutboxProcessing"));

// Payment gateway adapters.
// The resolver selects from the providers registered for this environment.
builder.Services.Configure<PaymentModule.Application.Common.Configuration.PaymentGatewayOptions>(
    builder.Configuration.GetSection("PaymentGateway"));
builder.Services.Configure<PaymentModule.Infrastructure.Configuration.PayHereOptions>(
    builder.Configuration.GetSection("PayHere"));

builder.Services.AddSingleton<IPaymentGateway, PayHereAdapter>();
if (builder.Configuration.GetValue<bool>("PayPal:Enabled"))
{
    builder.Services.Configure<PaymentModule.Infrastructure.Configuration.PayPalOptions>(
        builder.Configuration.GetSection("PayPal"));
    builder.Services.AddHttpClient("paypal").ConfigurePrimaryHttpMessageHandler(
        () => new HttpClientHandler { AllowAutoRedirect = false });
    builder.Services.AddSingleton<IPaymentGateway, PayPalAdapter>();
    builder.Services.AddHostedService<PaymentModule.Api.PayPalRecovery>();
}
if (builder.Environment.IsDevelopment())
    builder.Services.AddSingleton<IPaymentGateway, MockAdapter>();

builder.Services.AddSingleton<IPaymentGatewayResolver,
    PaymentModule.Infrastructure.Gateways.PaymentGatewayResolver>();

// Infrastructure Services
builder.Services.AddHttpContextAccessor();
builder.Services.AddScoped<ICurrentUserService, PaymentModule.Api.Services.CurrentUserService>();
builder.Services.AddScoped<IOutboxService, OutboxService>();
builder.Services.AddSingleton<IOutboxTrigger, OutboxTrigger>();
builder.Services.AddSingleton<PaymentModule.Infrastructure.Communication.Core.Connection.RabbitMqConnection>();
builder.Services.AddSingleton<PaymentModule.Infrastructure.Communication.Core.Connection.RabbitMqChannelPool>();
builder.Services.AddSingleton<PaymentModule.Infrastructure.Communication.Core.Connection.RabbitMqTopologyInitializer>();
builder.Services.AddTransient<IS2SHeaderGenerator, S2SHeaderGenerator>();
// New S2S helpers — HmacSigner is stateless so singleton is fine;
// S2SResponseSigningFilter is scoped so it can receive scoped dependencies if needed.
builder.Services.AddSingleton<HmacSigner>();
builder.Services.AddSingleton<SecurityHeadersHandler>();  // signs payloads + adds HTTP headers
builder.Services.AddSingleton<SecurityHeaderValidator>(); // validates incoming headers (replay, timestamp, HMAC)
builder.Services.AddHostedService<NonceCleanupService>();
builder.Services.AddScoped<S2SResponseSigningFilter>();
builder.Services.AddScoped<IRequestValidatorService, RequestValidatorService>();

// Outbox Processing Strategies
builder.Services.AddScoped<PaymentModule.Application.Common.Interfaces.IOutboxRetryPolicy,
    PaymentModule.Infrastructure.Communication.Core.Outbox.OutboxRetryPolicy>();
builder.Services.AddScoped<PaymentModule.Infrastructure.Communication.Core.Outbox.SequentialOutboxProcessingStrategy>();
builder.Services.AddScoped<PaymentModule.Infrastructure.Communication.Core.Outbox.ParallelOutboxProcessingStrategy>();
builder.Services.AddScoped<PaymentModule.Infrastructure.Communication.Core.Outbox.DistributedMultithreadedOutboxProcessingStrategy>();

// Webhook event handlers — each declares the WebhookEventType it serves, and the
// dispatcher (ProcessWebhookCommandHandler) routes to them by that type rather than
// by URL. Adding refund webhooks means adding one class and one line here.
builder.Services.AddScoped<PaymentModule.Application.Features.Payments.Webhooks.IWebhookEventHandler,
    PaymentModule.Application.Features.Payments.Webhooks.PaymentWebhookHandler>();
builder.Services.AddScoped<PaymentModule.Application.Features.Payments.Webhooks.IWebhookEventHandler,
    PaymentModule.Application.Features.Payments.Webhooks.CardSetupWebhookHandler>();
builder.Services.AddScoped<PaymentModule.Application.Features.Payments.Webhooks.IWebhookEventHandler,
    PaymentModule.Application.Features.Payments.Webhooks.RefundWebhookHandler>();

// Feature-Specific Notifiers
builder.Services.AddScoped<PaymentModule.Application.Features.Payments.Interfaces.IPaymentStatusNotifier, 
    PaymentModule.Infrastructure.Communication.Features.NotifyPaymentStatus.PaymentStatusNotifier>();
builder.Services.AddScoped<PaymentModule.Infrastructure.Communication.Core.Outbox.IOutboxMessageHandler, 
    PaymentModule.Infrastructure.Communication.Features.NotifyPaymentStatus.PaymentStatusNotifier>();
builder.Services.AddScoped<PaymentModule.Application.Features.Refunds.Interfaces.IRefundStatusNotifier,
    PaymentModule.Infrastructure.Communication.Features.NotifyRefundStatus.RefundStatusNotifier>();
builder.Services.AddScoped<PaymentModule.Infrastructure.Communication.Core.Outbox.IOutboxMessageHandler,
    PaymentModule.Infrastructure.Communication.Features.NotifyRefundStatus.RefundStatusNotifier>();
builder.Services.AddScoped<PaymentModule.Infrastructure.Communication.Core.Outbox.IOutboxDispatcher, 
    PaymentModule.Infrastructure.Communication.Core.Outbox.OutboxDispatcher>();

// Producers (Registered as concrete types or via Factory later)
builder.Services.AddSingleton<PaymentModule.Infrastructure.Communication.Core.Producers.RabbitMqProducer>();
builder.Services.AddHttpClient<PaymentModule.Infrastructure.Communication.Core.Producers.HttpProducer>()
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false })
    .RedactLoggedHeaders(_ => true);
builder.Services.AddSingleton<PaymentModule.Infrastructure.Communication.Core.Factory.ProducerFactory>();

// Reconciliation — asks providers what happened to payments whose notification never
// arrived. Without it, a lost webhook leaves a payment PENDING forever.
builder.Services.Configure<PaymentModule.Application.Common.Configuration.ReconciliationOptions>(
    builder.Configuration.GetSection("Reconciliation"));
builder.Services.AddScoped<PaymentModule.Application.Features.Payments.Reconciliation.IReconciliationService,
    PaymentModule.Application.Features.Payments.Reconciliation.ReconciliationService>();

// Status lookups (GET /payments/transactions/{orderId}) check a pending payment with its gateway
// at most once per order every few seconds, however often the customer presses refresh.
builder.Services.AddSingleton<PaymentModule.Application.Features.Payments.Queries.GetPaymentStatus.ProviderCheckThrottle>();

// Background Services
builder.Services.AddHostedService<OutboxBackgroundService>();
builder.Services.AddHostedService<ReconciliationBackgroundService>();

var communicationMode = builder.Configuration["PaymentServer:CommunicationMode"]
    ?? builder.Configuration["Messaging:Provider"]
    ?? "Http";

if (builder.Environment.IsProduction() && string.Equals(communicationMode, "Http", StringComparison.OrdinalIgnoreCase))
{
    foreach (var setting in new[] { "Webhooks:NotificationUrl", "Webhooks:RefundNotificationUrl", "Webhooks:SuspiciousActivityUrl" })
    {
        if (!Uri.TryCreate(builder.Configuration[setting], UriKind.Absolute, out var destination)
            || !PaymentModule.Infrastructure.Configuration.WebhookOptions.IsWebhookDestinationAllowed(destination))
        {
            throw new InvalidOperationException($"Set {setting} to a valid HTTPS webhook URL when HTTP messaging is enabled.");
        }
    }
}
if (string.Equals(communicationMode, "RabbitMq", StringComparison.OrdinalIgnoreCase))
{
    builder.Services.AddHostedService<PaymentModule.Infrastructure.Communication.Features.GetStoredCards.GetStoredCardsConsumer>();
    builder.Services.AddHostedService<PaymentModule.Infrastructure.Communication.Features.ReceiveAddCardRequests.AddCardConsumer>();
    builder.Services.AddHostedService<PaymentModule.Infrastructure.Communication.Features.ReceivePaymentCommands.PaymentIntentConsumer>();
    builder.Services.AddHostedService<PaymentModule.Infrastructure.Communication.Features.ReceiveRefundCommands.RefundConsumer>();
    Log.Information("[Configuration] RabbitMQ Consumers enabled (CommunicationMode: {Mode})", communicationMode);
}
else
{
    Log.Information("[Configuration] RabbitMQ Consumers disabled (CommunicationMode: {Mode})", communicationMode);
}

// Health Checks
builder.Services.AddHealthChecks()
    .AddNpgSql(connectionString!)
    .AddCheck<PaymentGatewayHealthCheck>("payment_gateway");

// API Versioning
builder.Services.AddApiVersioning(options =>
{
    options.DefaultApiVersion = new Asp.Versioning.ApiVersion(1);
    options.ReportApiVersions = true;
    options.AssumeDefaultVersionWhenUnspecified = true;
    options.ApiVersionReader = Asp.Versioning.ApiVersionReader.Combine(
        new Asp.Versioning.UrlSegmentApiVersionReader(),
        new Asp.Versioning.HeaderApiVersionReader("X-Api-Version")
    );
})
.AddMvc()
.AddApiExplorer(options =>
{
    options.GroupNameFormat = "'v'V";
    options.SubstituteApiVersionInUrl = true;
});

// Controllers and OpenAPI
// When enabled, the global filter signs S2S action responses.
builder.Services.AddScoped<PaymentModule.Api.Middleware.BadRequestExceptionFilter>();
builder.Services.AddControllers(options =>
{
    // Caller mistakes (ArgumentException / ValidationException from our code) → 400, not 500.
    options.Filters.AddService<PaymentModule.Api.Middleware.BadRequestExceptionFilter>();
    if (isNewS2s)
        options.Filters.AddService<S2SResponseSigningFilter>();
});
builder.Services.AddOpenApi();

var app = builder.Build();
_ = app.Services.GetRequiredService<IPaymentGatewayResolver>();

if (app.Configuration.GetValue("Database:MigrateOnStartup", true))
{
    await using var migrationScope = app.Services.CreateAsyncScope();
    var database = migrationScope.ServiceProvider.GetRequiredService<SecureDbContext>();
    await database.Database.MigrateAsync();
}

if (string.Equals(communicationMode, "RabbitMq", StringComparison.OrdinalIgnoreCase))
{
    using var initScope = app.Services.CreateScope();
    var topologyInitializer = initScope.ServiceProvider
        .GetRequiredService<PaymentModule.Infrastructure.Communication.Core.Connection.RabbitMqTopologyInitializer>();
    await topologyInitializer.InitializeAsync();
}

// Middleware Pipeline
if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}
else
{
    app.UseHsts();
}

app.UseHttpsRedirection();

// Serilog Request Logging
app.UseSerilogRequestLogging();

// S2S middleware reads the controller action selected by routing.
app.UseRouting();

// CORS
app.UseCors("AllowedOrigins");

// Rate Limiting
app.UseIpRateLimiting();

// Custom Middleware
// Log headers early for debugging and visibility
app.UseMiddleware<RequestHeaderLoggingMiddleware>();

// Log request body safely (redacts common sensitive fields)
app.UseMiddleware<RequestBodyLoggingMiddleware>();

app.UseMiddleware<TimestampValidatorMiddleware>();
app.UseMiddleware<NewS2SSecurityMiddleware>();
// Only authenticated S2S requests may look up a cached payment response.
app.UseMiddleware<IdempotencyMiddleware>();

// Routing
app.MapControllers();

// Health Check Endpoint
app.MapHealthChecks("/health", new HealthCheckOptions
{
    ResponseWriter = UIResponseWriter.WriteHealthCheckUIResponse
});

app.Run();

// Loads NEW + OLD S2S keys/secrets from .env for API key rotation.
// Order matters: NEW first so validators prefer it; OLD accepted as fallback.
static (string[] ApiKeys, string[] HmacSecrets) LoadS2SKeysFromEnv()
{
    var keys    = new List<string>();
    var secrets = new List<string>();

    var newKey    = DotNetEnv.Env.GetString("NEW_S2S_API_KEY");
    var oldKey    = DotNetEnv.Env.GetString("OLD_S2S_API_KEY");
    var newSecret = DotNetEnv.Env.GetString("NEW_S2S_HMAC_SECRET");
    var oldSecret = DotNetEnv.Env.GetString("OLD_S2S_HMAC_SECRET");

    if (!string.IsNullOrWhiteSpace(newKey))    keys.Add(newKey);
    if (!string.IsNullOrWhiteSpace(oldKey))    keys.Add(oldKey);
    if (!string.IsNullOrWhiteSpace(newSecret)) secrets.Add(newSecret);
    if (!string.IsNullOrWhiteSpace(oldSecret)) secrets.Add(oldSecret);

    return (keys.ToArray(), secrets.ToArray());
}
