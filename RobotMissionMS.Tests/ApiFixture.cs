using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using RobotMissionMS.DataAccess.Entities;
using RobotMissionMS.DataAccess.Persistence;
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
            host.ConfigureTestServices(services =>
            {
                services.RemoveAll<IHostedService>();
                services.Replace(ServiceDescriptor.Singleton<TimeProvider>(Clock));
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
    }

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

    public void Use(ApiReply session)
    {
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", session.Text("accessToken"));
        RefreshToken = session.Text("refreshToken");
    }

    public Task<ApiReply> GetAsync(string path) => SendAsync(HttpMethod.Get, path, null);
    public Task<ApiReply> PostAsync(string path, object? body = null) => SendAsync(HttpMethod.Post, path, body);
    public Task<ApiReply> PutAsync(string path, object body) => SendAsync(HttpMethod.Put, path, body);
    public Task<ApiReply> PatchAsync(string path, object body) => SendAsync(HttpMethod.Patch, path, body);
    public Task<ApiReply> DeleteAsync(string path) => SendAsync(HttpMethod.Delete, path, null);

    private async Task<ApiReply> SendAsync(HttpMethod method, string path, object? body)
    {
        using var request = new HttpRequestMessage(method, "/api/v1" + path);
        if (body is not null) request.Content = JsonContent.Create(body);
        using var response = await http.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        return new ApiReply((int)response.StatusCode, text.Length == 0 ? null : JsonNode.Parse(text), response.Content.Headers.ContentType?.MediaType);
    }
}

[CollectionDefinition("api")]
public sealed class ApiCollection : ICollectionFixture<ApiFixture>;
