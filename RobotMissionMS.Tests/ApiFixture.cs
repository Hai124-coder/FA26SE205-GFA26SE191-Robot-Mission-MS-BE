using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using RobotMissionMS.Business.Features.Plans.Services;
using RobotMissionMS.DataAccess.Entities;
using RobotMissionMS.DataAccess.Enums;
using RobotMissionMS.DataAccess.Persistence;
using RobotMissionMS.Seeder;
using Testcontainers.PostgreSql;
using Xunit;

namespace RobotMissionMS.Tests;

/// <summary>
/// The real API on a throw-away PostgreSQL container built from database/scripts (000, then 016 and later).
/// It never reads User Secrets and refuses to start on any other database.
/// </summary>
public sealed class ApiFixture : IAsyncLifetime
{
    public const string Password = "Mau-Test-12345";

    private readonly PostgreSqlContainer container = new PostgreSqlBuilder().WithImage("postgres:17").Build();
    private WebApplicationFactory<Program>? factory;
    private int accounts;

    public TestClock Clock { get; } = new();
    /// <summary>The AI scheduler of the API: off unless a test gives it an answer.</summary>
    public FakeAiScheduler Ai { get; } = new();
    public CommandStall Stall { get; } = new();
    public IServiceProvider Services => factory!.Services;
    /// <summary>Superuser of the container, for what the API itself never does (holding locks, ending sessions).</summary>
    public string AdminConnectionString => container.GetConnectionString();

    public async Task InitializeAsync()
    {
        await container.StartAsync();
        await RunScriptsAsync();

        var connection = container.GetConnectionString();
        factory = new WebApplicationFactory<Program>().WithWebHostBuilder(host =>
        {
            host.UseEnvironment("Testing"); // User Secrets are loaded in Development only.
            host.UseSetting("ConnectionStrings:DefaultConnection", connection);
            host.UseSetting("Jwt:Issuer", "rmms-test");
            host.UseSetting("Jwt:Audience", "rmms-test");
            host.UseSetting("Jwt:SigningKey", Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
            host.UseSetting("Mqtt:Enabled", "false");
            host.UseSetting("Schedules:Enabled", "false");
            host.UseSetting("Telemetry:CleanupEnabled", "false");
            host.UseSetting("Database:LockTimeout", "00:00:02");
            host.UseSetting("Database:IdleInTransactionTimeout", "00:00:04");
            host.ConfigureTestServices(services =>
            {
                services.RemoveAll<IHostedService>();
                services.Replace(ServiceDescriptor.Singleton<TimeProvider>(Clock));
                services.RemoveAll<IAiScheduler>();
                services.AddSingleton<IAiScheduler>(Ai);
                services.AddSingleton<IInterceptor>(Stall);
            });
        });

        var used = new NpgsqlConnectionStringBuilder(factory.Services.GetRequiredService<NpgsqlDataSource>().ConnectionString);
        var expected = new NpgsqlConnectionStringBuilder(connection);
        if (used.Host != expected.Host || used.Port != expected.Port || used.Database != expected.Database)
            throw new InvalidOperationException("The API is not using the test container. Stopping.");

        await SeedAsync();
    }

    public async Task DisposeAsync()
    {
        if (factory is not null) await factory.DisposeAsync();
        await container.DisposeAsync();
    }

    private async Task RunScriptsAsync()
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (!Directory.Exists(Path.Combine(folder!.FullName, "database", "scripts"))) folder = folder.Parent;
        var scripts = Directory.GetFiles(Path.Combine(folder.FullName, "database", "scripts"), "*.sql")
            .Where(file => Number(file) is 0 or >= 16).OrderBy(Number).ToList();
        await PsqlAsync("CREATE ROLE anon; CREATE ROLE authenticated; CREATE ROLE service_role; CREATE ROLE supabase_admin;");
        foreach (var script in scripts) await PsqlAsync(await File.ReadAllTextAsync(script));

        static int Number(string file) => int.Parse(Path.GetFileName(file)[..3]);
    }

    private async Task PsqlAsync(string sql)
    {
        var result = await container.ExecScriptAsync(sql);
        if (result.ExitCode != 0) throw new InvalidOperationException("Script failed: " + result.Stderr);
    }

    private async Task SeedAsync()
    {
        await DbAsync(async db =>
        {
            foreach (var name in new[] { "ADMIN", "OPERATOR", "SUPERVISOR" })
                if (!await db.Roles.AnyAsync(role => role.Name == name)) db.Roles.Add(new Role { Id = Guid.NewGuid(), Name = name });
            db.Zones.Add(new Zone { Id = Guid.NewGuid(), Code = "F2", Name = "Tầng 2 — Khối Nội", IsActive = true });
            db.Zones.Add(new Zone { Id = Guid.NewGuid(), Code = "F3", Name = "Tầng 3 — Khối Ngoại", IsActive = true });
            await db.SaveChangesAsync();
        });
        await AddUserAsync("Admin12345", "ADMIN", isFixed: true);
        await DbAsync(db => new ReferenceDataSeeder(db, Password).RunAsync());
        // A free robot leaves at once, unless a test is about the moment it waits for more orders.
        await SettingAsync("Scheduler.GatherSeconds", "0");
    }

    public Task SettingAsync(string key, string value) =>
        DbAsync(db => db.SystemSettings.Where(setting => setting.Key == key).ExecuteUpdateAsync(set => set.SetProperty(setting => setting.Value, value)));

    /// <summary>One look of the dispatch worker at a floor: the robots that are ready leave with what was chosen for them.</summary>
    public Task<DispatchPreview> DispatchAsync(string floor = "F2") => ServiceAsync<IDispatchService, DispatchPreview>(service => service.RunAsync(floor));

    /// <summary>Removes every mission, request, import, plan, trip, schedule and charging session, makes the seeded robots ready to work and turns the AI off.</summary>
    public async Task ClearOperationsAsync()
    {
        Clock.Offset = TimeSpan.Zero;
        Ai.Reset();
        Stall.Reset();
        Services.GetRequiredService<DispatchBoard>().Clear();
        await DbAsync(async db =>
        {
            await db.Zones.ExecuteUpdateAsync(set => set.SetProperty(zone => zone.DispatchPausedAt, (DateTime?)null).SetProperty(zone => zone.DispatchPausedByUserId, (Guid?)null));
            await db.Database.ExecuteSqlRawAsync("""
                TRUNCATE public."Missions", public."Requests", public."Batches", public."BatchRows", public."HospitalFiles", public."DispatchPlans",
                    public."Trips", public."Alerts", public."ActivityLogs", public."RobotCommandOutbox", public."ChargingSessions",
                    public."MissionScheduleRuns", public."MissionSchedules" CASCADE
                """);
            await db.Robots.ExecuteUpdateAsync(set => set.SetProperty(robot => robot.State, RobotState.Available).SetProperty(robot => robot.IsConnected, true)
                .SetProperty(robot => robot.AwaitingFirstConnection, false).SetProperty(robot => robot.Battery, 90)
                .SetProperty(robot => robot.SuspendRequestedAt, (DateTime?)null).SetProperty(robot => robot.CurrentX, (double?)null).SetProperty(robot => robot.CurrentY, (double?)null));
        });
    }

    public HubConnection Hub(string accessToken) => new HubConnectionBuilder().WithUrl(new Uri(factory!.Server.BaseAddress, "/hubs/ops"), options =>
    {
        options.HttpMessageHandlerFactory = _ => factory.Server.CreateHandler();
        options.Transports = HttpTransportType.LongPolling;
        options.AccessTokenProvider = () => Task.FromResult<string?>(accessToken);
    }).Build();

    public async Task DbAsync(Func<RobotMissionDbContext, Task> work)
    {
        using var scope = factory!.Services.CreateScope();
        await work(scope.ServiceProvider.GetRequiredService<RobotMissionDbContext>());
    }

    public async Task<T> DbAsync<T>(Func<RobotMissionDbContext, Task<T>> work)
    {
        using var scope = factory!.Services.CreateScope();
        return await work(scope.ServiceProvider.GetRequiredService<RobotMissionDbContext>());
    }

    public async Task<T> ServiceAsync<TService, T>(Func<TService, Task<T>> work) where TService : notnull
    {
        using var scope = factory!.Services.CreateScope();
        return await work(scope.ServiceProvider.GetRequiredService<TService>());
    }

    public async Task<string> AddUserAsync(string username, string role, bool isFixed = false, bool active = true, string? floor = null)
    {
        await DbAsync(async db =>
        {
            var user = new User
            {
                Id = Guid.NewGuid(), Username = username, FullName = "Tên " + username, IsActive = active, IsFixed = isFixed,
                RoleId = (await db.Roles.SingleAsync(value => value.Name == role)).Id,
                ZoneId = floor is null ? null : (await db.Zones.SingleAsync(value => value.Code == floor)).Id,
                CreatedAt = DateTime.UtcNow
            };
            user.PasswordHash = new PasswordHasher<User>().HashPassword(user, Password);
            db.Users.Add(user);
            await db.SaveChangesAsync();
            if (!active) await db.Users.Where(value => value.Id == user.Id).ExecuteUpdateAsync(set => set.SetProperty(value => value.IsActive, false));
        });
        return username;
    }

    /// <summary>A new Operator of F2 with the sample password.</summary>
    public Task<string> AddOperatorAsync(bool active = true) => AddUserAsync(NewName(), "OPERATOR", active: active, floor: "F2");

    public string NewName() => $"Test.{Interlocked.Increment(ref accounts)}";

    public ApiClient Client() => new(factory!.CreateClient());
    /// <summary>Plain HttpClient, to read response headers or send a raw body.</summary>
    public HttpClient RawClient() => factory!.CreateClient();

    public async Task<ApiClient> LoginAsync(string username, string password = Password)
    {
        var client = Client();
        var session = await client.PostAsync("/auth/login", new { username, password });
        Assert.Equal(200, session.Status);
        client.Use(session);
        return client;
    }

    public Task<ApiClient> AdminAsync() => LoginAsync("Admin12345");
}

public sealed class TestClock : TimeProvider
{
    public TimeSpan Offset { get; set; }
    public override DateTimeOffset GetUtcNow() => DateTimeOffset.UtcNow + Offset;

    /// <summary>Moves the clock to a time of the current Vietnamese day. Sign in first: tokens are checked against the real time.</summary>
    public void SetLocal(int hour, int minute)
    {
        var now = DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(7));
        Offset = now.Date.AddHours(hour).AddMinutes(minute) - now.DateTime;
    }
}

public sealed record ApiReply(int Status, JsonNode? Body, string? MediaType)
{
    public string? Text(string name) => Body?[name]?.ToString();

    public void IsProblem(int status, string type, string? detail = null)
    {
        Assert.Equal(status, Status);
        Assert.Equal("application/problem+json", MediaType);
        Assert.Equal(type, Text("type"));
        if (detail is null) Assert.False(string.IsNullOrWhiteSpace(Text("detail")));
        else Assert.Equal(detail, Text("detail"));
    }
}

public sealed class ApiClient(HttpClient http)
{
    public string? RefreshToken { get; private set; }
    public string AccessToken { get; private set; } = string.Empty;

    public void Use(ApiReply session)
    {
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", session.Text("accessToken"));
        RefreshToken = session.Text("refreshToken");
        AccessToken = session.Text("accessToken")!;
    }

    public Task<ApiReply> GetAsync(string path) => SendAsync(HttpMethod.Get, path, null);
    public Task<ApiReply> PostAsync(string path, object? body = null) => SendAsync(HttpMethod.Post, path, body);
    /// <summary>A write that names the version of the data it was made for (If-Match).</summary>
    public Task<ApiReply> SendIfMatchAsync(HttpMethod method, string path, string version, object? body = null) => SendAsync(method, path, body, version);
    /// <summary>A form that names itself (Idempotency-Key), so that the same form sent again is recognised.</summary>
    public Task<ApiReply> SendKeyedAsync(string path, string key, object body) => SendAsync(HttpMethod.Post, path, body, key: key);
    public Task<ApiReply> PutAsync(string path, object body) => SendAsync(HttpMethod.Put, path, body);
    public Task<ApiReply> PatchAsync(string path, object body) => SendAsync(HttpMethod.Patch, path, body);
    public Task<ApiReply> DeleteAsync(string path) => SendAsync(HttpMethod.Delete, path, null);

    public Task<byte[]> DownloadAsync(string path) => http.GetByteArrayAsync("/api/v1" + path);

    public async Task<ApiReply> UploadAsync(string path, byte[] content, string? fileName = "yeu-cau.xlsx")
    {
        using var form = new MultipartFormDataContent();
        if (fileName is null) form.Add(new StringContent("x"), "other");
        else form.Add(new ByteArrayContent(content), "file", fileName);
        using var response = await http.PostAsync("/api/v1" + path, form);
        return await ReadAsync(response);
    }

    private async Task<ApiReply> SendAsync(HttpMethod method, string path, object? body, string? ifMatch = null, string? key = null)
    {
        using var request = new HttpRequestMessage(method, "/api/v1" + path);
        if (ifMatch is not null) request.Headers.TryAddWithoutValidation("If-Match", $"\"{ifMatch}\"");
        if (key is not null) request.Headers.Add("Idempotency-Key", key);
        if (body is not null) request.Content = JsonContent.Create(body);
        using var response = await http.SendAsync(request);
        return await ReadAsync(response);
    }

    private static async Task<ApiReply> ReadAsync(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        return new ApiReply((int)response.StatusCode, text.Length == 0 ? null : JsonNode.Parse(text), response.Content.Headers.ContentType?.MediaType);
    }
}

[CollectionDefinition("api")]
public sealed class ApiCollection : ICollectionFixture<ApiFixture>;
