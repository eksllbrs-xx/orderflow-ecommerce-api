using System.Net.Http.Headers;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using OrderFlow.Api.Data;
using OrderFlow.Api.Features.Auth;
using OrderFlow.Api.Features.Cart;
using OrderFlow.Api.Features.Checkout;
using OrderFlow.Api.Features.Orders;
using OrderFlow.Api.Features.Payments;
using OrderFlow.Api.Features.Products;
using OrderFlow.Api.Features.Reports;
using OrderFlow.Api.Infrastructure.Auth;
using OrderFlow.Api.Infrastructure.Payments;
using OrderFlow.Api.Infrastructure;
using Scalar.AspNetCore;
using Serilog;

var builder = WebApplication.CreateBuilder(args);

// Structured logging; levels and sinks come from the "Serilog" section of configuration.
builder.Services.AddSerilog((services, logger) => logger
    .ReadFrom.Configuration(builder.Configuration)
    .ReadFrom.Services(services)
    .Enrich.FromLogContext());

var mySql = builder.Configuration.GetConnectionString("OrderFlowDb")
    ?? throw new InvalidOperationException("Connection string 'OrderFlowDb' is missing. Set ConnectionStrings__OrderFlowDb (see README).");
var redis = builder.Configuration.GetConnectionString("Redis")
    ?? throw new InvalidOperationException("Connection string 'Redis' is missing. Set ConnectionStrings__Redis (see README).");

builder.Services.AddDbContext<OrderFlowDbContext>(options => options.UseMySQL(mySql));
builder.Services.AddHostedService<DatabaseInitializer>();
builder.Services.AddOrderFlowCaching(redis, builder.Configuration);

// A single clock for the whole app, so tests can control time.
builder.Services.AddSingleton(TimeProvider.System);

// Every error response uses the RFC 9457 ProblemDetails format.
builder.Services.AddProblemDetails();
builder.Services.AddExceptionHandler<DomainValidationExceptionHandler>();
builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));
builder.Services.AddValidation();
builder.Services.AddOpenApi(options => options.AddDocumentTransformer<BearerSecuritySchemeTransformer>());
builder.Services.AddOrderFlowHealthChecks();
builder.Services.AddOrderFlowAuth();
builder.Services.AddOptions<CheckoutOptions>()
    .BindConfiguration(CheckoutOptions.SectionName)
    .ValidateDataAnnotations()
    .ValidateOnStart();
builder.Services.AddScoped<IdempotencyGate>();
builder.Services.AddScoped<OrderExpiry>();
builder.Services.AddHostedService<OrderExpiryWorker>();

// Payments (ADR-001, ADR-004)
builder.Services.AddOptions<PaymentsOptions>()
    .BindConfiguration(PaymentsOptions.SectionName)
    .ValidateDataAnnotations()
    .ValidateOnStart();
builder.Services.AddHttpClient<IPaymentGateway, FakePayGateway>(FakePayGateway.HttpClientName, (services, http) =>
{
    var payments = services.GetRequiredService<IOptions<PaymentsOptions>>().Value;
    http.BaseAddress = new Uri(payments.BaseUrl.TrimEnd('/') + "/");
    http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", payments.ApiKey);
    http.Timeout = TimeSpan.FromSeconds(10);
});
builder.Services.AddScoped<PaymentWebhookProcessor>();
builder.Services.AddReports();

var app = builder.Build();

app.UseTrustedProxies(); // first, so rate limiting and logs see the real client address (ADR-011)
app.UseExceptionHandler();
app.UseStatusCodePages();
app.UseSerilogRequestLogging();

app.UseAuthentication();
app.UseAuthorization();
app.UseRateLimiter();

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
    app.MapScalarApiReference(); // interactive API docs at /scalar
}

app.MapOrderFlowHealthChecks();
app.MapAuthEndpoints();
app.MapProductEndpoints();
app.MapCartEndpoints();
app.MapCheckoutEndpoints();
app.MapOrderEndpoints();
app.MapFulfilmentEndpoints();
app.MapPaymentEndpoints();
app.MapReportEndpoints();

app.Run();

// Exposes the implicit Program class to WebApplicationFactory in the integration tests.
public partial class Program;
