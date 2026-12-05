using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using RobotMissionMS.Business.Features.Plans.Services;
using RobotMissionMS.DataAccess.Entities;
using RobotMissionMS.DataAccess.Enums;
using Xunit;

namespace RobotMissionMS.Tests;

/// <summary>Backend ↔ AI scheduler (contracts/ai-api.md). No database: the AI service is replaced by a fake HTTP handler.</summary>
public sealed class AiPlannerClientTests
{
    private static readonly DateTime Now = new(2026, 12, 5, 1, 0, 0, DateTimeKind.Utc);
    private static readonly Guid MedType = Guid.NewGuid();
    private static readonly PlannerRobot Med01 = new(Guid.NewGuid(), "MED-01", MedType, 4, "F2-CS-PH", 1.0, Now);
    private static readonly PlannerRobot Med02 = new(Guid.NewGuid(), "MED-02", MedType, 4, "F2-CS-PH", 1.0, Now);
    private static readonly PlannerMission Urgent = new(Guid.NewGuid(), "NV-1", MedType, "F2-PHARM", "F2-ICU", MissionPriority.Urgent, null, 90);
    private static readonly PlannerMission Normal = new(Guid.NewGuid(), "NV-2", MedType, "F2-PHARM", "F2-WARD-A", MissionPriority.Normal, Now.AddMinutes(30), 40);

    private static PlanningContext Context(params PlannerRobot[] ready) => new()
    {
        Zone = new Zone { Id = Guid.NewGuid(), Code = "F2" }, Map = null,
        Settings = new PlannerSettings(Now, "F2", 60, 60, 0.005m,
            new Dictionary<MissionPriority, decimal> { [MissionPriority.Normal] = 1, [MissionPriority.High] = 3, [MissionPriority.Urgent] = 6 },
            new Dictionary<Guid, string> { [MedType] = "MED_CART" }),
        MinBattery = 20, Robots = ready, Ready = ready, Pending = [Urgent, Normal],
        Missions = new Dictionary<Guid, Mission>
        {
            [Urgent.Id] = new() { Id = Urgent.Id, CreatedAt = Now.AddMinutes(-2) },
            [Normal.Id] = new() { Id = Normal.Id, CreatedAt = Now.AddMinutes(-1) }
        },
        LocationsByNode = new Dictionary<string, Guid>(), Routes = MapRoutes.Empty
    };

    private static (AiPlannerClient Client, FakeHandler Handler) Client(Func<HttpRequestMessage, Task<HttpResponseMessage>> answer, bool enabled = true, bool down = false)
    {
        var handler = new FakeHandler(answer);
        var options = new AiPlannerOptions { Enabled = enabled, BaseUrl = "http://ai.test", TimeoutSeconds = 1 };
        return (new AiPlannerClient(new HttpClient(handler), options, new Outage(down)), handler);
    }

    private static Task<HttpResponseMessage> Json(string body, HttpStatusCode code = HttpStatusCode.OK) =>
        Task.FromResult(new HttpResponseMessage(code) { Content = new StringContent(body, Encoding.UTF8, "application/json") });

    [Fact]
    public async Task Sends_free_robots_tasks_and_backend_rules_to_POST_plan()
    {
        var (client, handler) = Client(_ => Json("""{"plans":[]}"""));
        await client.PlanAsync(Context(Med01), new Dictionary<Guid, int> { [Med01.Id] = 77 });

        Assert.Equal("http://ai.test/plan", handler.Uri!.ToString());
        var body = JsonNode.Parse(handler.Body!)!;
        Assert.True(body["config"]!["onePickupPerTrip"]!.GetValue<bool>()); // BR-10: the backend allows one pickup per trip
        Assert.Equal(6, body["config"]!["priorityWeight"]!["URGENT"]!.GetValue<double>());
        Assert.Equal(60, body["config"]!["serviceSeconds"]!.GetValue<int>());
        Assert.Equal("MED-01", body["robots"]![0]!["robotId"]!.ToString());
        Assert.Equal(77, body["robots"]![0]!["battery"]!.GetValue<int>());
        Assert.Equal("MED_CART", body["tasks"]![0]!["robotType"]!.ToString());
        Assert.Equal("F2-PHARM", body["tasks"]![0]!["pickup"]!.ToString());
        Assert.Null(body["tasks"]![0]!["deadline"]); // no deadline: the AI uses its default
        Assert.NotNull(body["distances"]!["F2-CS-PH"]);
    }

    [Fact]
    public async Task Reads_delivery_order_from_DELIVER_stops()
    {
        var (client, _) = Client(_ => Json("""
            {"plans":[{"robotId":"MED-01","taskIds":["NV-1","NV-2"],"stops":[
              {"seq":1,"nodeId":"F2-PHARM","action":"PICKUP","taskIds":["NV-1","NV-2"]},
              {"seq":2,"nodeId":"F2-WARD-A","action":"DELIVER","taskIds":["NV-2"]},
              {"seq":3,"nodeId":"F2-ICU","action":"DELIVER","taskIds":["NV-1"]}]}],
             "score":{"draft":5.7,"final":2.9},"meta":{"elapsedMs":2.5,"algorithm":"greedy-insertion"}}
            """));
        var suggestion = await client.PlanAsync(Context(Med01), new Dictionary<Guid, int>());

        Assert.NotNull(suggestion);
        var trip = Assert.Single(suggestion!.Trips);
        Assert.Equal("MED-01", trip.RobotCode);
        Assert.Equal(["NV-2", "NV-1"], trip.TaskCodes);
        Assert.Equal(2.9, suggestion.FinalScore);
        Assert.Equal("greedy-insertion", suggestion.Algorithm);
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError, """{"error":"x"}""")]
    [InlineData(HttpStatusCode.BadRequest, """{"error":"thiếu trường"}""")]
    [InlineData(HttpStatusCode.OK, "not json")]
    public async Task Error_or_bad_body_means_fallback(HttpStatusCode code, string body)
    {
        var (client, _) = Client(_ => Json(body, code));
        Assert.Null(await client.PlanAsync(Context(Med01), new Dictionary<Guid, int>()));
    }

    [Fact]
    public async Task Too_slow_means_fallback()
    {
        var (client, _) = Client(async request => { await Task.Delay(TimeSpan.FromSeconds(5)); return new HttpResponseMessage(HttpStatusCode.OK); });
        var started = DateTime.UtcNow;
        Assert.Null(await client.PlanAsync(Context(Med01), new Dictionary<Guid, int>()));
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(4));
    }

    [Fact]
    public async Task Service_down_means_fallback()
    {
        var (client, _) = Client(_ => throw new HttpRequestException("connection refused"));
        Assert.Null(await client.PlanAsync(Context(Med01), new Dictionary<Guid, int>()));
    }

    [Fact]
    public async Task Disabled_or_aiDown_does_not_call_the_service()
    {
        var (off, offHandler) = Client(_ => Json("""{"plans":[]}"""), enabled: false);
        var (down, downHandler) = Client(_ => Json("""{"plans":[]}"""), down: true);
        Assert.Null(await off.PlanAsync(Context(Med01), new Dictionary<Guid, int>()));
        Assert.Null(await down.PlanAsync(Context(Med01), new Dictionary<Guid, int>()));
        Assert.Equal(0, offHandler.Calls + downHandler.Calls);
    }

    [Fact]
    public async Task No_free_robot_does_not_call_the_service()
    {
        var busy = Med02 with { AvailableAt = Now.AddMinutes(5) };
        var (client, handler) = Client(_ => Json("""{"plans":[]}"""));
        Assert.False(client.HasWork(Context(busy))); // nothing to ask: the backend must not report the AI as down
        Assert.True(client.HasWork(Context(Med01)));
        Assert.Null(await client.PlanAsync(Context(busy), new Dictionary<Guid, int>()));
        Assert.Equal(0, handler.Calls);
    }

    private sealed class Outage(bool down) : IAiOutage
    {
        public bool IsDown => down;
    }

    private sealed class FakeHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> answer) : HttpMessageHandler
    {
        public int Calls { get; private set; }
        public Uri? Uri { get; private set; }
        public string? Body { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            Uri = request.RequestUri;
            Body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            var response = answer(request);
            return await response.WaitAsync(cancellationToken);
        }
    }
}
