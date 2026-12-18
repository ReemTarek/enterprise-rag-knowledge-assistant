using EnterpriseRag.API.Auth;
using EnterpriseRag.API.Health;
using EnterpriseRag.API.Http;
using EnterpriseRag.API.Middleware;
using EnterpriseRag.API.Services;
using EnterpriseRag.Application;
using EnterpriseRag.Application.Abstractions;
using EnterpriseRag.Infrastructure;
using EnterpriseRag.Shared.Options;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Options;
using Serilog;
using Serilog.Formatting.Compact;

var builder = WebApplication.CreateBuilder(args);

builder.Host.UseSerilog((context, services, logger) =>
{
    logger
        .ReadFrom.Configuration(context.Configuration)
        .ReadFrom.Services(services)
        .Enrich.FromLogContext();

    if (context.HostingEnvironment.IsDevelopment())
    {
        logger.WriteTo.Console();
    }
    else
    {
        logger.WriteTo.Console(new RenderedCompactJsonFormatter());
    }
});

builder.Services.AddValidatedOptions<ForwardedHeadersSettings>(builder.Configuration, ForwardedHeadersSettings.SectionName);
// Not read from builder.Configuration here: WebApplicationFactory (tests) and host-level sources add configuration
// after this top-level code runs, so the settings are resolved from the built service provider below.
builder.Services.AddOptions<ForwardedHeadersOptions>().Configure<IOptions<ForwardedHeadersSettings>>((options, settings) =>
{
    var forwarded = settings.Value;
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    options.ForwardLimit = forwarded.ForwardLimit;
    // Only configured peers are trusted: drop the framework defaults (loopback).
    options.KnownIPNetworks.Clear();
    options.KnownProxies.Clear();
    foreach (var network in forwarded.KnownNetworks)
    {
        options.KnownIPNetworks.Add(System.Net.IPNetwork.Parse(network));
    }

    foreach (var proxy in forwarded.KnownProxies)
    {
        options.KnownProxies.Add(System.Net.IPAddress.Parse(proxy));
    }
});

builder.Services.AddHttpContextAccessor();
builder.Services.AddScoped<ICurrentUserService, HttpCurrentUserService>();
builder.Services.AddApplication();
builder.Services.AddInfrastructure(builder.Configuration);
builder.Services.AddValidatedOptions<AiOptions>(builder.Configuration, "Ai");
builder.Services.AddValidatedOptions<RagOptions>(builder.Configuration, "Rag");

builder.Services.AddControllers()
    // Malformed JSON gets a generic model-state message instead of the parser's (which can quote the input).
    // Enums are strings only: integers ("globalRole": 1) are rejected with 400 instead of silently mapping to a role.
    .AddJsonOptions(options =>
    {
        options.AllowInputFormatterExceptionMessages = false;
        options.JsonSerializerOptions.Converters.Add(
            new System.Text.Json.Serialization.JsonStringEnumConverter(namingPolicy: null, allowIntegerValues: false));
    });
builder.Services.AddApiAuthentication();
builder.Services.AddValidatedOptions<RateLimitOptions>(builder.Configuration, RateLimitOptions.SectionName);
builder.Services.AddApiRateLimiting();

builder.Services.AddApiHealthChecks();
builder.Services.AddProblemDetails(options =>
    options.CustomizeProblemDetails = context =>
    {
        // Covers ProblemDetails produced by MVC (e.g. automatic model-validation 400s) as well: every body gets a type
        // from the ProblemTypes scheme (framework RFC 9110 defaults are replaced), a traceId and the correlationId.
        context.ProblemDetails.Type = ProblemTypes.Resolve(context.ProblemDetails);
        var correlationId = CorrelationIdMiddleware.Get(context.HttpContext);
        if (correlationId is not null)
        {
            context.ProblemDetails.Extensions.TryAdd("correlationId", correlationId);
        }
    });
builder.Services.AddExceptionHandler<GlobalExceptionHandler>();

if (builder.Environment.IsDevelopment())
{
    builder.Services.AddEndpointsApiExplorer();
    builder.Services.AddSwaggerGen();
}

var app = builder.Build();

if (app.Services.GetRequiredService<IOptions<ForwardedHeadersSettings>>().Value.Enabled)
{
    // First: correlation, logging and rate limiting must see the real client address.
    app.UseForwardedHeaders();
}

app.UseMiddleware<CorrelationIdMiddleware>();
app.UseSerilogRequestLogging();
app.UseExceptionHandler();

if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

app.UseRouting();
app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();

app.MapGet("/", () => "EnterpriseRag API").AllowAnonymous();
app.MapHealthEndpoints();
app.MapControllers();

app.Run();

public partial class Program;
