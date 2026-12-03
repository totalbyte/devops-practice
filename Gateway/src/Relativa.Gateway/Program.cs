using System.Security.Claims;
using System.Text;

using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.IdentityModel.Tokens;

using Prometheus;

using Relativa.Gateway.Middleware;
using Relativa.Gateway.OpenApi;

using Scalar.AspNetCore;

using Serilog;
using Serilog.Events;
using Serilog.Templates;

using Yarp.ReverseProxy.Transforms;

Log.Logger = new LoggerConfiguration()
    .MinimumLevel.Information()
    .MinimumLevel.Override("Microsoft.AspNetCore", LogEventLevel.Warning)
    .Enrich.WithProperty("Version", Environment.GetEnvironmentVariable("APP_VERSION") ?? "dev")
    .WriteTo.Console(new ExpressionTemplate(
        "{ {time: @t, level: @l, msg: @m, method: RequestMethod, route: Route, status: StatusCode, " +
        "duration_ms: Round(Elapsed, 1), version: Version, source: SourceContext, exception: @x} }\n"))
    .WriteTo.File("logs/gateway-.log", rollingInterval: RollingInterval.Day)
    .CreateLogger();

try
{
    var builder = WebApplication.CreateBuilder(args);
    builder.Host.UseSerilog();

    var config = builder.Configuration;

    builder.Services.Configure<ForwardedHeadersOptions>(options =>
    {
        options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    });

    builder.Services
        .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
        .AddJwtBearer(options =>
        {
            options.MapInboundClaims = false;
            options.TokenValidationParameters = new TokenValidationParameters
            {
                ValidateIssuer = true,
                ValidIssuer = config["Jwt:Issuer"],
                ValidateAudience = true,
                ValidAudience = config["Jwt:Audience"],
                ValidateIssuerSigningKey = true,
                IssuerSigningKey = new SymmetricSecurityKey(
                    Encoding.UTF8.GetBytes(config["Jwt:SecretKey"]!)),
                ValidateLifetime = true
            };
            // SignalR sends the JWT as ?access_token= because WebSocket doesn't support
            // custom headers. Read the token from the query string for hub routes.
            options.Events = new JwtBearerEvents
            {
                OnMessageReceived = context =>
                {
                    var accessToken = context.Request.Query["access_token"];
                    var path = context.HttpContext.Request.Path;
                    if (!string.IsNullOrEmpty(accessToken) && path.HasValue &&
                        path.Value.Contains("/hubs/", StringComparison.OrdinalIgnoreCase))
                    {
                        context.Token = accessToken;
                    }
                    return Task.CompletedTask;
                }
            };
        });

    builder.Services.AddCors(options =>
    {
        options.AddDefaultPolicy(policy =>
        {
            var allowAnyOriginForDev = config.GetValue<bool>("Cors:AllowAnyOriginForDev");
            var origins = config.GetSection("Cors:Origins").Get<string[]>()
                ?? [];

            if (allowAnyOriginForDev)
            {
                policy.AllowAnyOrigin()
                    .AllowAnyHeader()
                    .AllowAnyMethod();
                return;
            }

            if (origins.Length == 0)
            {
                Log.Warning(
                    "CORS is enabled at gateway but Cors:Origins is empty and Cors:AllowAnyOriginForDev is false. " +
                    "Cross-origin browser requests will be blocked.");
                return;
            }

            policy.WithOrigins(origins)
                .AllowAnyHeader()
                .AllowAnyMethod()
                .AllowCredentials();
        });
    });

    builder.Services.AddHttpClient("openapi")
        .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });

    builder.Services.AddAuthorization();
    builder.Services.AddReverseProxy()
        .LoadFromConfig(config.GetSection("ReverseProxy"))
        .AddTransforms(transformContext =>
        {
            // The Gateway is the single point of JWT validation. Downstream
            // services trust these headers instead of re-validating tokens,
            // which keeps authentication logic in one place (SRP) and avoids
            // duplicating JWT config across every service.
            //
            // Unconditionally strip any incoming values so a client cannot
            // spoof identity by sending these headers directly. Only values
            // derived from the validated principal are forwarded.
            transformContext.AddRequestTransform(context =>
            {
                context.ProxyRequest.Headers.Remove("X-User-Id");
                context.ProxyRequest.Headers.Remove("X-User-Email");

                var principal = context.HttpContext.User;
                if (principal.Identity?.IsAuthenticated != true)
                {
                    return ValueTask.CompletedTask;
                }

                var sub = principal.FindFirstValue("sub");
                if (!string.IsNullOrEmpty(sub))
                {
                    context.ProxyRequest.Headers.TryAddWithoutValidation("X-User-Id", sub);
                }

                var email = principal.FindFirstValue("email");
                if (!string.IsNullOrEmpty(email))
                {
                    context.ProxyRequest.Headers.TryAddWithoutValidation("X-User-Email", email);
                }

                return ValueTask.CompletedTask;
            });
        });

    builder.Services.AddOpenApi();
    builder.Services.AddExceptionHandler<GlobalExceptionHandler>();
    builder.Services.AddProblemDetails();

    var app = builder.Build();

    app.UseForwardedHeaders();
    app.UseExceptionHandler();
    app.UseSerilogRequestLogging(options =>
    {
        options.GetLevel = (context, _, exception) =>
            IsInfrastructurePath(context.Request.Path) ? LogEventLevel.Verbose
            : exception is not null || context.Response.StatusCode >= 500 ? LogEventLevel.Error
            : LogEventLevel.Information;
        options.EnrichDiagnosticContext = (diagnostic, context) =>
            diagnostic.Set("Route", RouteTemplate(context));
    });
    app.UseWhen(context => !IsInfrastructurePath(context.Request.Path), branch => branch.UseHttpMetrics());
    app.UseCors();

    var failRate = config.GetValue<double>("FAIL_RATE");
    if (failRate > 0)
    {
        Log.Warning("FAIL_RATE is {FailRate}: that share of requests gets an injected 500", failRate);
        app.Use(async (context, next) =>
        {
            if (!IsInfrastructurePath(context.Request.Path) && Random.Shared.NextDouble() < failRate)
            {
                context.Response.StatusCode = StatusCodes.Status500InternalServerError;
                await context.Response.WriteAsJsonAsync(new { error = "injected failure" });
                return;
            }

            await next(context);
        });
    }

    app.MapOpenApi();
    app.MapAggregatedOpenApi();
    app.MapScalarApiReference(options =>
    {
        options.Title = "Relativa API";
        options.OpenApiRoutePattern = "/openapi/aggregated.json";
    });

    app.MapGet("/health", () => Results.Ok(new { status = "ok", service = "relativa-gateway" }))
        .AllowAnonymous();

    var appVersion = builder.Configuration["APP_VERSION"] ?? "dev";
    app.MapGet("/version", () => Results.Ok(new
    {
        service = "relativa-gateway",
        version = appVersion,
        instance = Environment.MachineName,
    }))
        .AllowAnonymous();

    app.UseAuthentication();
    app.UseAuthorization();

    app.MapMetrics();
    app.MapReverseProxy().RequireAuthorization();

    app.Run();

    static bool IsInfrastructurePath(PathString path) =>
        path.StartsWithSegments("/health") || path.StartsWithSegments("/metrics");

    static string RouteTemplate(HttpContext context) =>
        (context.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText ?? "unmatched";
}
catch (Exception ex)
{
    Log.Fatal(ex, "Gateway terminated unexpectedly");
}
finally
{
    Log.CloseAndFlush();
}

public partial class Program;
