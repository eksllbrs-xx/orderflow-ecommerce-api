using System.Text.Json.Serialization;
using OrderFlow.FakePay;
using OrderFlow.FakePay.Payments;
using Scalar.AspNetCore;
using Serilog;

// FakePay: a payment-gateway simulator, so OrderFlow can be built and tested without
// a real payment provider account (ADR-001). No real money or card data is involved.
var builder = WebApplication.CreateBuilder(args);

builder.Services.AddSerilog((services, logger) => logger
    .ReadFrom.Configuration(builder.Configuration)
    .ReadFrom.Services(services)
    .Enrich.FromLogContext());

builder.Services.AddProblemDetails();
builder.Services.AddOpenApi();
builder.Services.AddHealthChecks();
builder.Services.AddValidation();
builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));
builder.Services.AddOptions<FakePayOptions>()
    .BindConfiguration(FakePayOptions.SectionName)
    .ValidateDataAnnotations()
    .ValidateOnStart();
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<PaymentStore>();
builder.Services.AddSingleton<WebhookOutbox>();
builder.Services.AddHostedService<WebhookDispatcher>();
builder.Services.AddHttpClient(WebhookDispatcher.HttpClientName, http => http.Timeout = TimeSpan.FromSeconds(10));

var app = builder.Build();

app.UseExceptionHandler();
app.UseStatusCodePages();
app.UseSerilogRequestLogging();

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
    app.MapScalarApiReference();
}

app.MapHealthChecks("/health").WithTags("Health");
app.MapPaymentEndpoints();

app.Run();

namespace OrderFlow.FakePay
{
    /// <summary>
    /// Marker for WebApplicationFactory in the integration tests. Both FakePay and the API have a public
    /// top-level Program class, so the test project references FakePay under an alias and uses this type.
    /// </summary>
    public sealed class FakePayEntryPoint;
}
