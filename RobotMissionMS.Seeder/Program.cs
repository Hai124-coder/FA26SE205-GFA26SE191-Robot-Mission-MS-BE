using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Npgsql;
using RobotMissionMS.DataAccess.Persistence;
using RobotMissionMS.Seeder;

if (args.Length != 1 || args[0] is not ("--preview" or "--apply" or "--demo" or "--history" or "--create-admin" or "--export-maps"))
{
    Console.WriteLine("Usage: dotnet run --project RobotMissionMS.Seeder -- --preview|--apply|--demo|--history|--create-admin|--export-maps");
    Console.WriteLine("Requires DOTNET_ENVIRONMENT=Development. Preview validates inserts then rolls back. --demo needs --apply first and adds the last 14 days too; --history adds only those 14 days to a database that already has the demo data.");
    return args.Length == 1 && args[0] == "--help" ? 0 : 1;
}
if (Environment.GetEnvironmentVariable("DOTNET_ENVIRONMENT") != "Development")
{
    Console.Error.WriteLine("Seeder only runs with DOTNET_ENVIRONMENT=Development.");
    return 1;
}

try
{
    var config = new ConfigurationBuilder()
        .AddUserSecrets<ReferenceDataSeeder>(optional: true)
        .AddEnvironmentVariables().Build();
    var connectionString = config.GetConnectionString("DefaultConnection")
        ?? throw new InvalidOperationException("Missing ConnectionStrings:DefaultConnection (API User Secrets or environment).");
    var target = new NpgsqlConnectionStringBuilder(connectionString);
    // The shared team database is read-only for this tool (CLAUDE.md rule 1).
    if (config.GetConnectionString("SharedConnection") is { Length: > 0 } sharedConnection)
    {
        var shared = new NpgsqlConnectionStringBuilder(sharedConnection);
        if (string.Equals(shared.Host, target.Host, StringComparison.OrdinalIgnoreCase) && shared.Username == target.Username
            && shared.Database == target.Database)
            throw new InvalidOperationException("DefaultConnection points to the shared database. Refusing to write.");
    }
    Console.WriteLine($"Target: DefaultConnection; mode: {args[0]}");
    await using var source = DatabaseDataSource.Create(connectionString);
    var options = new DbContextOptionsBuilder<RobotMissionDbContext>().UseNpgsql(source).Options;
    await using var db = new RobotMissionDbContext(options);
    if (args[0] == "--create-admin")
    {
        await AdminBootstrapper.RunAsync(db);
        return 0;
    }
    if (args[0] == "--export-maps")
    {
        var outputDir = Path.Combine(Directory.GetCurrentDirectory(), "webots", "maps");
        Directory.CreateDirectory(outputDir);
        await MapSeeder.ExportMapJsonAsync("F2", Path.Combine(outputDir, "F2.json"));
        await MapSeeder.ExportMapJsonAsync("F3", Path.Combine(outputDir, "F3.json"));
        Console.WriteLine($"Exported F2.json and F3.json to {outputDir}");
        return 0;
    }
    await using var transaction = await db.Database.BeginTransactionAsync();
    // Serializes concurrent runs of this seeder until commit/rollback.
    await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(726667, 1)");
    if (args[0] == "--demo") await new DemoDataSeeder(db).RunAsync();
    if (args[0] is "--demo" or "--history") await new HistoryDataSeeder(db).RunAsync();
    else await new ReferenceDataSeeder(db, config["Seeder:DefaultPassword"]).RunAsync();
    if (args[0] is "--apply" or "--demo" or "--history")
    {
        await transaction.CommitAsync();
        Console.WriteLine("Committed successfully.");
    }
    else
    {
        await transaction.RollbackAsync();
        Console.WriteLine("Preview passed. All inserts rolled back; no seed data saved.");
    }
    return 0;
}
catch (Exception ex)
{
    // Do not print connection strings, server detail or payloads containing credentials.
    var postgres = ex as PostgresException ?? ex.InnerException as PostgresException;
    Console.Error.WriteLine(postgres is not null
        ? $"Seed failed: PostgreSQL {postgres.SqlState}, constraint {postgres.ConstraintName ?? "n/a"}. Transaction rolled back."
        : ex is InvalidOperationException ? ex.Message
        : $"Seed failed ({ex.GetType().Name}). No transaction committed. Check connection/configuration.");
    return 1;
}
