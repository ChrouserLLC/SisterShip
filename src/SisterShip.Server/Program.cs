using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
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

// ---- Pipeline ----
app.UseRateLimiter();
app.UseCors();

if (!isProduction)
{
    app.UseExceptionHandler("/health");
}

app.MapHealthChecks("/healthz");
app.MapV1(app.Services.GetRequiredService<IStore>(),
          app.Services.GetRequiredService<IMetaAttestationService>());

// Prune stale room entries so the directory does not advertise dead rooms.
var store = app.Services.GetRequiredService<IStore>();
var timer = new Timer(_ => store.PruneStaleRooms(), null, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));

app.Lifetime.ApplicationStopping.Register(() => timer.Dispose());

log.LogInformation("SisterShip listening. Attestation enabled={Enabled}, configured={Configured}",
    metaOptions.Enabled, metaOptions.AppId.Length > 0 && metaOptions.AppSecret.Length > 0);

app.Run();
