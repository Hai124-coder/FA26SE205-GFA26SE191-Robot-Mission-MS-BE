using RobotMissionMS.Business.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using RobotMissionMS.Api.Extensions;
using RobotMissionMS.Api.Authorization;
using RobotMissionMS.Api.Contracts;
using RobotMissionMS.Api.Errors;
using RobotMissionMS.Api.Realtime;
using RobotMissionMS.Business.Features.Plans.Services;
using RobotMissionMS.Business.Features.Trips.Services;
using RobotMissionMS.Business.Features.Tasks.Services;
using RobotMissionMS.Business.Features.ActivityLogs.Services;
using RobotMissionMS.Business.Features.Incidents.Services;
using RobotMissionMS.Business.Features.Users.Services;
using RobotMissionMS.DataAccess.Persistence;
using RobotMissionMS.Api.Development;
using Microsoft.AspNetCore.RateLimiting;
using System.Threading.RateLimiting;

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.ConfigureKestrel(options => options.AddServerHeader = false); // do not announce "Server: Kestrel"

// LocalConnection is the Postgres in Docker that dev-up -Db Local starts (docs/06 3.14).
var connectionName = builder.Configuration.GetValue("Database:ConnectionName", "DefaultConnection")!;
var connectionString = builder.Configuration.GetConnectionString(connectionName)
    ?? throw new InvalidOperationException(
        $"Set ConnectionStrings:{connectionName} in User Secrets or environment variables.");
// The shared team database is read-only (CLAUDE.md rule 1).
if (builder.Configuration.GetConnectionString("SharedConnection") is { Length: > 0 } sharedConnection)
{
    var (shared, used) = (new NpgsqlConnectionStringBuilder(sharedConnection), new NpgsqlConnectionStringBuilder(connectionString));
    if (connectionName == "SharedConnection" || string.Equals(shared.Host, used.Host, StringComparison.OrdinalIgnoreCase)
        && shared.Username == used.Username && shared.Database == used.Database)
        throw new InvalidOperationException($"ConnectionStrings:{connectionName} points to the shared database. Refusing to start.");
}
builder.Services.AddSingleton<NpgsqlDataSource>(_ => DatabaseDataSource.Create(connectionString));
var transactionTimeouts = new TransactionTimeoutInterceptor(
    builder.Configuration.GetValue("Database:LockTimeout", TimeSpan.FromSeconds(5)),
    builder.Configuration.GetValue("Database:IdleInTransactionTimeout", TimeSpan.FromSeconds(60)));
builder.Services.AddDbContext<RobotMissionDbContext>((services, options) =>
    options.UseNpgsql(services.GetRequiredService<NpgsqlDataSource>(), npgsql => npgsql.ExecutionStrategy(dependencies => new DatabaseRetryStrategy(dependencies)))
        .AddInterceptors([transactionTimeouts, .. services.GetServices<IInterceptor>()]));
builder.Services.AddSingleton<DevelopmentFixtureState>();

var frontendOrigins = builder.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>() ?? [];
builder.Services.AddCors(options => options.AddPolicy("Frontend", policy =>
    policy.WithOrigins(frontendOrigins)
        .AllowAnyHeader()
        .AllowAnyMethod()));

builder.Services.AddControllers(options => BindingMessages.UseVietnamese(options.ModelBindingMessageProvider)).ConfigureApiBehaviorOptions(options =>
    options.InvalidModelStateResponseFactory = context =>
    {
        var details = new Microsoft.AspNetCore.Mvc.ValidationProblemDetails(BindingMessages.Errors(context.ModelState))
        {
            Type = FrontendProblems.Validation.Code, Status = FrontendProblems.Validation.Status, Detail = FrontendProblems.Validation.Detail
        };
        return new Microsoft.AspNetCore.Mvc.BadRequestObjectResult(details) { ContentTypes = { "application/problem+json" } };
    });
builder.Services.AddRateLimiter(options =>
{
    options.OnRejected = (context, _) => new ValueTask(FrontendProblems.TooManyRequests.WriteAsync(context.HttpContext));
    options.AddPolicy("forgot-password", context =>
    RateLimitPartition.GetFixedWindowLimiter(
        context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 5, Window = TimeSpan.FromMinutes(10), QueueLimit = 0, AutoReplenishment = true }));
});
builder.Services.AddExceptionHandler<FrontendExceptionHandler>();
builder.Services.AddSignalR();
builder.Services.AddSingleton<LoginThrottle>(); // wrong-password lock per username (in memory)
builder.Services.AddSingleton<UserConnections>();
builder.Services.AddSingleton<IUserConnections>(services => services.GetRequiredService<UserConnections>());
builder.Services.AddSingleton<IOperationsRealtimePublisher, OperationsRealtimePublisher>();
builder.Services.AddSingleton<MapChangeNotifier>();
builder.Services.AddSingleton<CatalogChangeNotifier>();
builder.Services.AddSingleton<ScheduleChangeNotifier>();
builder.Services.AddScoped<RobotChangeNotifier>();
builder.Services.AddSingleton<IRobotStateRealtimePublisher, OperationsRobotRealtimePublisher>();
builder.Services.AddScoped<ITripRealtimePublisher, OperationsTripRealtimePublisher>();
builder.Services.AddScoped<IPlanRealtimePublisher, OperationsPlanRealtimePublisher>();
builder.Services.AddScoped<IMissionRealtimePublisher, OperationsMissionRealtimePublisher>();
builder.Services.AddScoped<IActivityRealtimePublisher, OperationsActivityRealtimePublisher>();
builder.Services.AddScoped<IIncidentRealtimePublisher, OperationsIncidentRealtimePublisher>();
builder.Services.AddSingleton<IToastPublisher, OperationsToastPublisher>();
builder.Services.AddAuthConfiguration(builder.Configuration);
builder.Services.AddAuthServices();
builder.Services.AddUserServices();
builder.Services.AddRobotServices();
builder.Services.AddFloorServices();
builder.Services.AddLocationServices();
builder.Services.AddChargingStationServices();
builder.Services.AddMapServices();
builder.Services.AddConfigurationServices();
builder.Services.AddItemCatalogServices();
builder.Services.AddMissionTypeServices();
builder.Services.AddRequestServices();
builder.Services.AddTaskServices();
builder.Services.AddPlanServices(builder.Configuration);
builder.Services.AddIncidentServices();
builder.Services.AddReportServices();
builder.Services.AddActivityLogServices();
builder.Services.AddScheduleServices(builder.Configuration);
builder.Services.AddMqttOutbox(builder.Configuration);
builder.Services.AddImportServices();
builder.Services.AddJwtBearerAuthentication();
// Learn more about configuring Swagger/OpenAPI at https://aka.ms/aspnetcore/swashbuckle
builder.Services.AddEndpointsApiExplorer();
//builder.Services.AddSwaggerGen();

builder.Services.AddSwaggerGen(options =>
{
    options.AddSecurityDefinition("Bearer",
        new Microsoft.OpenApi.Models.OpenApiSecurityScheme
        {
            Name = "Authorization",
            Type = Microsoft.OpenApi.Models.SecuritySchemeType.Http,
            Scheme = "bearer",
            BearerFormat = "JWT",
            Description = "Nhập accessToken, không thêm tiền tố Bearer."
        });

    options.AddSecurityRequirement(
        new Microsoft.OpenApi.Models.OpenApiSecurityRequirement
        {
            {
                new Microsoft.OpenApi.Models.OpenApiSecurityScheme
                {
                    Reference = new Microsoft.OpenApi.Models.OpenApiReference
                    {
                        Type = Microsoft.OpenApi.Models.ReferenceType.SecurityScheme,
                        Id = "Bearer"
                    }
                },
                Array.Empty<string>()
            }
        });
});

var app = builder.Build();

app.UseExceptionHandler(_ => { });

// Basic security headers on every answer (the API returns JSON only; Swagger UI needs its own scripts).
app.Use(async (context, next) =>
{
    var headers = context.Response.Headers;
    headers["X-Content-Type-Options"] = "nosniff";
    headers["X-Frame-Options"] = "DENY";
    headers["Referrer-Policy"] = "no-referrer";
    headers["Permissions-Policy"] = "camera=(), microphone=(), geolocation=()";
    if (!context.Request.Path.StartsWithSegments("/swagger"))
        headers["Content-Security-Policy"] = "default-src 'none'; frame-ancestors 'none'";
    await next();
});
if (!app.Environment.IsDevelopment())
    app.UseHsts();

// Configure the HTTP request pipeline.
if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
    app.MapGet("/health/database", async (RobotMissionDbContext db, CancellationToken cancellationToken) =>
        await db.Database.CanConnectAsync(cancellationToken)
            ? Results.Ok(new { status = "connected" })
            : Results.StatusCode(StatusCodes.Status503ServiceUnavailable))
        .WithTags("Health");
}

if (!app.Environment.IsDevelopment())
    app.UseHttpsRedirection();

// Must run before authentication so browser OPTIONS preflight requests from
// the separately hosted Vite frontend are handled without requiring a token.
app.UseCors("Frontend");
app.UseAuthentication();
// A request with the wrong body type is matched to the framework's 415 endpoint, which has no [Authorize]:
// answer 401 first when nobody is signed in, so the API never says more than "sign in" to a stranger.
app.Use(async (context, next) =>
{
    if (context.GetEndpoint()?.DisplayName == "415 HTTP Unsupported Media Type"
        && context.User.Identity?.IsAuthenticated != true && context.Request.Path.StartsWithSegments("/api"))
    {
        await FrontendProblems.Unauthenticated.WriteAsync(context);
        return;
    }
    await next();
});
app.UseMiddleware<MustChangePasswordMiddleware>();
app.UseAuthorization();
app.UseRateLimiter();

app.MapControllers();
app.MapHub<OperationsHub>("/hubs/ops");

app.Run();

// For WebApplicationFactory in RobotMissionMS.Tests.
public partial class Program;
