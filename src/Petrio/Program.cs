using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using Petrio;
using Petrio.Auth;
using Petrio.Data;
using Petrio.Endpoints;
using Petrio.Federation;
using Petrio.Middleware;
using Petrio.Network;
using Petrio.Services;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Options;

var moderate = args.Length > 0 && args[0] == "moderate";
var builder = WebApplication.CreateBuilder(moderate ? [] : args);

builder.WebHost.ConfigureKestrel(kestrel => kestrel.Limits.MaxRequestBodySize = 256 * 1024);
builder.Services.AddOptions<PetrioOptions>()
    .BindConfiguration(PetrioOptions.Section)
    .PostConfigure(options => options.Validate());
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton(services =>
{
    var options = services.GetRequiredService<IOptions<PetrioOptions>>().Value;
    var environment = services.GetRequiredService<IHostEnvironment>();
    return new Database(
        Path.Combine(environment.ContentRootPath, options.Database),
        options.JournalMode,
        services.GetRequiredService<TimeProvider>());
});
builder.Services.AddSingleton<ActorKey>();
builder.Services.AddSingleton<IActivityPubDocuments, ActivityPubDocuments>();
builder.Services.AddSingleton<IFederationService, FederationService>();
builder.Services.AddSingleton<ISessionService, SessionService>();
builder.Services.AddSingleton<ISocialSignIn, SocialSignIn>();
builder.Services.AddSingleton<IDiscussionService, DiscussionService>();
builder.Services.AddSingleton<IUrlDiscussionService, UrlDiscussionService>();
builder.Services.AddSingleton<IPostCatalog, PostCatalog>();
builder.Services.AddSingleton<IModerationService, ModerationService>();
builder.Services.AddSingleton<IDatabaseAdminService, DatabaseAdminService>();
builder.Services.AddHostedService<FederationWorker>();
builder.Services.AddHostedService<BlogRepliesWorker>();

builder.Services.AddHttpClient(PublicHttp.ClientName, PublicHttp.Configure)
    .ConfigurePrimaryHttpMessageHandler(PublicHttp.CreateHandler);
builder.Services.AddHttpClient(idunno.AtProto.HttpClientOptions.AtProtoHttpClient, PublicHttp.Configure)
    .ConfigurePrimaryHttpMessageHandler(PublicHttp.CreateHandler);

builder.Services.AddProblemDetails();
builder.Services.AddExceptionHandler<ApiExceptionHandler>();
builder.Services.AddValidation();
builder.Services.AddOpenApi();
builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.NumberHandling = JsonNumberHandling.Strict;
    options.SerializerOptions.PropertyNameCaseInsensitive = false;
    options.SerializerOptions.AllowDuplicateProperties = false;
    options.SerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull;
    options.SerializerOptions.Converters.Add(new JsonStringEnumConverter());
});
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(context =>
    {
        var federation = context.Request.Path.StartsWithSegments("/ap") || context.Request.Path.StartsWithSegments("/.well-known");
        return RateLimitPartition.GetFixedWindowLimiter(
            $"{(federation ? "ap" : "web")}:{context.Connection.RemoteIpAddress}",
            _ => new FixedWindowRateLimiterOptions { PermitLimit = federation ? 1200 : 300, Window = TimeSpan.FromMinutes(15) });
    });
    options.AddPolicy(DiscussionEndpoints.WritePolicy, context => RateLimitPartition.GetFixedWindowLimiter(
        context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 30, Window = TimeSpan.FromMinutes(15) }));
    options.OnRejected = async (context, cancellationToken) =>
    {
        var problems = context.HttpContext.RequestServices.GetRequiredService<IProblemDetailsService>();
        await problems.WriteAsync(new ProblemDetailsContext
        {
            HttpContext = context.HttpContext,
            ProblemDetails =
            {
                Status = StatusCodes.Status429TooManyRequests,
                Title = "Too Many Requests",
                Detail = "Too many requests. Please wait a few minutes and try again.",
            },
        });
    };
});

var app = builder.Build();
var settings = app.Services.GetRequiredService<IOptions<PetrioOptions>>().Value;
var database = app.Services.GetRequiredService<Database>();
if (moderate)
{
    return Moderation.Run(app.Services.GetRequiredService<IModerationService>(), database, args[1..], Console.Out);
}

try
{
    await app.Services.GetRequiredService<IPostCatalog>().RefreshAsync(CancellationToken.None);
}
catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or IOException)
{
    using var connection = database.Open();
    if (Dapper.SqlMapper.ExecuteScalar<long>(connection, "SELECT COUNT(*) FROM threads") == 0)
    {
        throw;
    }

    app.Logger.LogWarning("Using stored articles; the post manifest is unavailable: {Reason}", exception.Message);
}

app.Logger.LogInformation(
    "Discussions for {Blog} at {Origin}; moderation {Moderation}; SQLite {Path} in {JournalMode} mode",
    settings.BlogOrigin, settings.Origin, settings.Moderated ? "on" : "off", database.Path, database.JournalMode);

app.UseExceptionHandler();
app.UseStatusCodePages();
app.Use((context, next) =>
{
    var headers = context.Response.Headers;
    headers.XContentTypeOptions = "nosniff";
    headers["Referrer-Policy"] = "no-referrer";
    headers.CacheControl = "no-store";
    headers.ContentSecurityPolicy =
        "default-src 'none'; script-src 'self'; style-src 'self'; connect-src 'self'; img-src 'self'; " +
        $"base-uri 'none'; form-action 'self'; frame-ancestors 'self' {settings.BlogOrigin}";
    if (context.Request.Path.StartsWithSegments("/api") || context.Request.Path.StartsWithSegments("/auth"))
    {
        const long jsonLimit = 20 * 1024;
        if (context.Request.ContentLength > jsonLimit)
        {
            throw new BadHttpRequestException("Request is too large.", StatusCodes.Status413PayloadTooLarge);
        }

        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
        {
            limit.MaxRequestBodySize = jsonLimit;
        }
    }

    return next(context);
});
app.UseRateLimiter();
app.UseStaticFiles(new StaticFileOptions
{
    RequestPath = "/assets",
    FileProvider = app.Environment.WebRootFileProvider,
});

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}

app.MapSite();
app.MapDiscussion();
app.MapAuth();
app.MapActivityPub();
app.MapAdmin();

app.Run();
return 0;

/// <summary>The application entry point, exposed for integration tests.</summary>
public partial class Program;
