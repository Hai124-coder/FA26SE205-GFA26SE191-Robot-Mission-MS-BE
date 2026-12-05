using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using RobotMissionMS.DataAccess.Enums;

namespace RobotMissionMS.Business.Features.Plans.Services;

/// <summary>Settings of the AI scheduler service (section "AiScheduler"). See contracts/ai-api.md in the Simulator-AI repo.</summary>
public sealed class AiPlannerOptions
{
    public bool Enabled { get; set; }
    public string BaseUrl { get; set; } = "http://127.0.0.1:8000";
    /// <summary>The contract says: no answer in 5 seconds means the fallback rule is used.</summary>
    public int TimeoutSeconds { get; set; } = 5;
    /// <summary>Real speed / nominal speed. Measured on Webots: 0.72. Null keeps the default of the AI service.</summary>
    public double? SpeedFactor { get; set; }
    /// <summary>% battery used per metre. Null keeps the default of the AI service.</summary>
    public double? BatteryPerMeter { get; set; }
}

/// <summary>Lets the demo switch the AI off (aiDown of /dev/state) without stopping the service.</summary>
public interface IAiOutage
{
    bool IsDown { get; }
}

/// <summary>One trip proposed by the AI: robot code and mission codes in delivery order.</summary>
public sealed record AiTrip(string RobotCode, IReadOnlyList<string> TaskCodes);

public sealed record AiPlanSuggestion(IReadOnlyList<AiTrip> Trips, double? DraftScore, double? FinalScore, double? ElapsedMs, string? Algorithm);

public interface IAiPlannerClient
{
    /// <summary>Null when the AI is off, down, too slow or answers something unusable: the caller then uses the fallback rule.</summary>
    Task<AiPlanSuggestion?> PlanAsync(PlanningContext context, IReadOnlyDictionary<Guid, int> battery, CancellationToken cancellationToken = default);

    /// <summary>False when there is nothing to ask (no free robot or no mission with a pickup): not an AI failure.</summary>
    bool HasWork(PlanningContext context);
}

/// <summary>
/// Calls POST /plan of the AI scheduler. The AI only proposes who takes which missions and in which order;
/// the backend checks the proposal again (type, slots, one pickup per trip) and computes times itself.
/// </summary>
public sealed class AiPlannerClient(HttpClient http, AiPlannerOptions options, IAiOutage? outage = null) : IAiPlannerClient
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    public async Task<AiPlanSuggestion?> PlanAsync(PlanningContext context, IReadOnlyDictionary<Guid, int> battery, CancellationToken cancellationToken = default)
    {
        if (!options.Enabled || outage?.IsDown == true) return null;
        var request = BuildRequest(context, battery);
        if (request is null) return null;

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(Math.Max(1, options.TimeoutSeconds)));
        try
        {
            using var response = await http.PostAsJsonAsync(new Uri(new Uri(options.BaseUrl.TrimEnd('/') + "/"), "plan"), request, Json, timeout.Token);
            if (!response.IsSuccessStatusCode) return null;
            var body = await response.Content.ReadFromJsonAsync<AiResponse>(Json, timeout.Token);
            return body is null ? null : ToSuggestion(body);
        }
        catch (Exception error) when (error is HttpRequestException or TaskCanceledException or JsonException or NotSupportedException)
        {
            // Network error, timeout or a body that is not the contract: the fallback rule takes over.
            if (cancellationToken.IsCancellationRequested) throw;
            return null;
        }
    }

    public bool HasWork(PlanningContext context) => BuildRequest(context, new Dictionary<Guid, int>()) is not null;

    /// <summary>Only robots that can start now (the AI takes free robots only) and missions with a pickup point.</summary>
    public AiRequest? BuildRequest(PlanningContext context, IReadOnlyDictionary<Guid, int> battery)
    {
        var settings = context.Settings;
        string Type(Guid id) => settings.TypeNames.TryGetValue(id, out var name) ? name : id.ToString("D");
        var robots = context.Ready.Where(robot => robot.Home is not null && robot.AvailableAt is { } at && at <= settings.Now)
            .Select(robot => new AiRobot(robot.Code, Type(robot.TypeId), robot.Home!, battery.GetValueOrDefault(robot.Id, 100), robot.SpeedMs, robot.Slots)).ToList();
        var tasks = context.Pending.Where(mission => mission.Pickup is not null)
            .Select(mission => new AiTask(mission.Code, Priority(mission.Priority), Type(mission.RobotTypeId), mission.Pickup!, mission.Dest, 1,
                Utc(context.Missions.TryGetValue(mission.Id, out var entity) ? entity.CreatedAt : settings.Now), mission.Deadline is { } deadline ? Utc(deadline) : null)).ToList();
        if (robots.Count == 0 || tasks.Count == 0) return null;

        var points = robots.Select(robot => robot.Node).Concat(tasks.SelectMany(task => new[] { task.Pickup, task.Dropoff })).Distinct().ToList();
        var distances = points.ToDictionary(from => from, from => points.Where(to => to != from).ToDictionary(to => to, to => Math.Round(context.Routes.Distance(from, to), 2)));
        var config = new AiConfig(settings.StopSeconds, options.SpeedFactor, options.BatteryPerMeter, context.MinBattery, true,
            settings.Weights.ToDictionary(pair => Priority(pair.Key), pair => (double)pair.Value));
        return new AiRequest(Utc(settings.Now), config, robots, tasks, distances);
    }

    private static AiPlanSuggestion? ToSuggestion(AiResponse body)
    {
        if (body.Plans is null) return null;
        var trips = body.Plans.Where(plan => !string.IsNullOrWhiteSpace(plan.RobotId)).Select(plan =>
        {
            // Delivery order comes from the DELIVER stops; taskIds is the fallback when stops are missing.
            var ordered = plan.Stops?.Where(stop => stop.Action is "DELIVER" or "DROP").OrderBy(stop => stop.Seq)
                .SelectMany(stop => stop.TaskIds ?? []).Distinct().ToList();
            return new AiTrip(plan.RobotId!, ordered is { Count: > 0 } ? ordered : plan.TaskIds ?? []);
        }).ToList();
        return new AiPlanSuggestion(trips, body.Score?.Draft, body.Score?.Final, body.Meta?.ElapsedMs, body.Meta?.Algorithm);
    }

    private static string Priority(MissionPriority priority) => priority switch
    {
        MissionPriority.Urgent => "URGENT",
        MissionPriority.High => "HIGH",
        _ => "NORMAL"
    };

    private static string Utc(DateTime at) => DateTime.SpecifyKind(at, DateTimeKind.Utc).ToString("yyyy-MM-ddTHH:mm:ssZ");

    public sealed record AiRequest(string Now, AiConfig Config, IReadOnlyList<AiRobot> Robots, IReadOnlyList<AiTask> Tasks,
        IReadOnlyDictionary<string, Dictionary<string, double>> Distances);
    public sealed record AiConfig(int ServiceSeconds, double? SpeedFactor, double? BatteryPerMeter, int MinBattery, bool OnePickupPerTrip,
        IReadOnlyDictionary<string, double> PriorityWeight);
    public sealed record AiRobot(string RobotId, string Type, string Node, int Battery, double Speed, int Slots);
    public sealed record AiTask(string TaskId, string Priority, string RobotType, string Pickup, string Dropoff, int Slots, string CreatedAt, string? Deadline);

    private sealed record AiResponse(List<AiPlan>? Plans, AiScore? Score, AiMeta? Meta);
    private sealed record AiPlan(string? RobotId, List<string>? TaskIds, List<AiStop>? Stops);
    private sealed record AiStop(int Seq, string? NodeId, string? Action, List<string>? TaskIds);
    private sealed record AiScore(double? Draft, double? Final);
    private sealed record AiMeta(double? ElapsedMs, string? Algorithm);
}
