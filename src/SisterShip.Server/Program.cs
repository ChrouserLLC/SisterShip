using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using SisterShip.Server.Api;
using SisterShip.Server.Data;
using SisterShip.Server.Services;

var builder = WebApplication.CreateBuilder(args);

// ---- Configuration ----
builder.Services.Configure<MetaOptions>(builder.Configuration.GetSection("Meta"));

var isProduction = builder.Environment.IsProduction();

builder.WebHost.ConfigureKestrel(options =>
{
    // ListenLocalhost binds 127.0.0.1 only, so a containerised host (Render,
    // Docker, Fly) starts but cannot route traffic to it. ListenAnyIP binds
    // 0.0.0.0, which is also fine for local development.
    //
    // Render and most PaaS providers inject PORT; fall back to Urls:Port and
    // then 5199 so local runs are unchanged.
    var port = builder.Configuration.GetValue<int?>("PORT")
        ?? builder.Configuration.GetValue<int?>("Urls:Port")
        ?? 5199;
    options.ListenAnyIP(port);
});

// ---- Services ----
// MetaOptions is consumed as a plain POCO by the attestation service, so bind
// it directly rather than through IOptions<T>.
var metaOptions = builder.Configuration.GetSection("Meta").Get<MetaOptions>() ?? new MetaOptions();
builder.Services.AddSingleton(metaOptions);

builder.Services.AddSingleton<IStore, IStore>();

// Typed HttpClient supplies both the service and its HttpClient dependency.
builder.Services.AddHttpClient<IMetaAttestationService, MetaAttestationService>();

// Render (and most PaaS hosts) terminate TLS at a proxy, so every request
// arrives from the proxy's address. Without this, the per-IP rate limit below
// is one shared bucket for every player: 120 requests a minute for the whole
// game. Trust X-Forwarded-For from the platform proxy only (one hop).
builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    options.ForwardLimit = 1;
    // The platform proxy's address is not fixed, so the known lists are cleared;
    // ForwardLimit = 1 means only the hop the proxy appended is used.
    options.KnownNetworks.Clear();
    options.KnownProxies.Clear();
});

builder.Services.AddCors(options => options.AddDefaultPolicy(policy =>
    policy.AllowAnyOrigin().AllowAnyHeader().AllowAnyMethod()));
builder.Services.AddHealthChecks();

// ---- Rate limiting ----
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.GlobalLimiter = System.Threading.RateLimiting.PartitionedRateLimiter.Create<
        HttpContext, string>(context =>
        System.Threading.RateLimiting.RateLimitPartition.GetFixedWindowLimiter(
            context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            _ => new System.Threading.RateLimiting.FixedWindowRateLimiterOptions
            {
                PermitLimit = isProduction ? 120 : 1000,
                Window = System.TimeSpan.FromSeconds(60),
                QueueLimit = 0
            }));
});

var app = builder.Build();

var log = app.Services.GetRequiredService<ILogger<Program>>();

// ---- Fail fast: never serve production with the attestation bypass on ----
if (isProduction && metaOptions.DevBypass)
{
    log.LogCritical("Meta:DevBypass is TRUE in Production. Refusing to start.");
    return;
}

if (isProduction && metaOptions.Enabled && !metaOptions.DevBypass &&
    (metaOptions.AppId.Length == 0 || metaOptions.AppSecret.Length == 0))
{
    log.LogWarning("Meta:Enabled is true but Meta:AppId / Meta:AppSecret are not set. " +
                   "Every attestation will return UNAVAILABLE.");
}

// ---- Pipeline ----
app.UseForwardedHeaders();

// Unhandled exceptions become a JSON ApiResult the client can parse, rather
// than an HTML error page (or a redirect to a route that does not exist).
app.UseExceptionHandler(errorApp => errorApp.Run(async ctx =>
{
    ctx.Response.StatusCode = StatusCodes.Status500InternalServerError;
    await ctx.Response.WriteAsJsonAsync(new SisterShip.Shared.ApiResult
    {
        Success = false,
        Error = "Internal server error.",
        ErrorCode = "SERVER_ERROR"
    });
}));

app.UseRateLimiter();
app.UseCors();

app.MapHealthChecks("/healthz");
app.MapV1(app.Services.GetRequiredService<IStore>(),
          app.Services.GetRequiredService<IMetaAttestationService>(),
          metaOptions);

// Prune stale room entries so the directory does not advertise dead rooms.
var store = app.Services.GetRequiredService<IStore>();
var timer = new Timer(_ => store.PruneStaleRooms(), null, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));

app.Lifetime.ApplicationStopping.Register(() => timer.Dispose());

log.LogInformation("SisterShip listening. Attestation enabled={Enabled}, required={Required}, configured={Configured}",
    metaOptions.Enabled, metaOptions.Required, metaOptions.AppId.Length > 0 && metaOptions.AppSecret.Length > 0);

app.Run();
