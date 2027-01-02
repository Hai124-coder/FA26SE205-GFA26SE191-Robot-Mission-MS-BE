using System.Net;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using RobotMissionMS.Api.Ai;
using RobotMissionMS.Api.Development;
using RobotMissionMS.Business.Features.Plans.DTOs;
using RobotMissionMS.Business.Features.Plans.Services;
using RobotMissionMS.DataAccess.Entities;
using RobotMissionMS.DataAccess.Enums;
using Xunit;

namespace RobotMissionMS.Tests;

/// <summary>Plans made by the AI scheduler, and the fallback when it is off, down or breaks a rule (draftPlan() of engine.js).</summary>
[Collection("api")]
public sealed class AiPlanTests(ApiFixture api) : IAsyncLifetime
{
    private ApiClient oper = null!;

    public async Task InitializeAsync()
    {
        await api.ClearOperationsAsync();
        oper = await api.LoginAsync("Operator1");
    }

    public Task DisposeAsync()
    {
        api.Ai.Reset();
        return Task.CompletedTask;
    }

    private async Task<string> AddAsync(string item = "TH-NORA", string priority = "NORMAL", string department = "F2-ICU")
    {
        var created = await oper.PostAsync("/requests", new { department, itemCode = item, quantity = "5", priority, note = priority == "URGENT" ? "BS trực yêu cầu" : null });
        Assert.Equal(201, created.Status);
        return created.Body!["tasks"]![0]!["id"]!.ToString();
    }

    /// <summary>The floor is paused, so what was chosen stays on the screen.</summary>
    private async Task<JsonNode> ChosenAsync()
    {
        await oper.PostAsync("/dispatch/pause");
        await api.DispatchAsync();
        return (await oper.GetAsync("/dispatch")).Body!;
    }

    /// <summary>The AI gives every medicine mission to one robot, in the order of the request.</summary>
    private void AnswerAllTo(string robot) => (api.Ai.Enabled, api.Ai.Answer) = (true, request =>
        new AiPlanReply([FakeAiScheduler.Trip(robot, "F2-PHARM", request.Tasks.Where(task => task.RobotType == "MED_CART").ToList())], new AiPlanMeta("test", 1)));

    private Task<int> OpenAiDownAsync() => api.DbAsync(db => db.Alerts.CountAsync(alert => alert.AlertType == "AI_DOWN" && alert.Status != AlertStatus.Resolved));

    private static List<string> Ids(JsonNode? list) => list!.AsArray().Select(item => item!["id"]!.ToString()).ToList();
    private static List<string> Robots(JsonNode plan) => plan["next"]!.AsArray().Select(trip => trip!["robotId"]!.ToString()).ToList();

    [Fact]
    public async Task The_AI_batches_several_drops_into_one_trip()
    {
        var urgent = await AddAsync(priority: "URGENT");
        var ward = await AddAsync(department: "F2-WARD-A");
        var peds = await AddAsync(department: "F2-PEDS");
        AnswerAllTo("MED-01");
        var plan = await ChosenAsync();

        Assert.Equal("AI", plan["source"]!.ToString());
        Assert.Equal(["MED-01"], Robots(plan));
        Assert.Equal(new[] { urgent, ward, peds }.Order(), Ids(plan["next"]![0]!["tasks"]).Order());
        Assert.Empty(plan["waiting"]!.AsArray());
        Assert.Equal(0, await OpenAiDownAsync());

        var request = api.Ai.Requests.Single();
        Assert.Equal(["MED-01", "MED-02", "SUP-01"], request.Robots.Select(robot => robot.RobotId).Order());
        Assert.Equal(("MED_CART", "F2-CS-PH", 4), (request.Robots[0].Type, request.Robots[0].Node, request.Robots[0].Slots));
        Assert.Equal((6d, 1d, 2), (request.Config.PriorityWeight["URGENT"], request.Config.PriorityWeight["NORMAL"], request.Config.PriorityWeight.Count));
        Assert.Equal((300d, 0.005, 60d, true), (request.Config.GraceSeconds, request.Config.Beta, request.Config.ServiceSeconds, request.Config.OnePickupPerTrip));
        Assert.Equal(new[] { urgent, ward, peds }.Order(), request.Tasks.Select(task => task.TaskId).Order());
        Assert.All(request.Tasks, task => Assert.Equal("F2-PHARM", task.Pickup));
        Assert.True(request.Distances["F2-CS-PH"]["F2-PHARM"] > 0);
        // BR-12: the AI checks the battery for the whole trip. A mission without an appointment is due by its age and priority.
        Assert.Equal((90, 20d, 0.15, 15d), (request.Robots[0].Battery, request.Config.MinBattery, request.Config.BatteryPerMeter, request.Config.ReserveBattery));
        var created = await api.DbAsync(db => db.Missions.ToDictionaryAsync(mission => mission.MissionCode, mission => mission.CreatedAt));
        Assert.Equal([(urgent, 15d), (ward, 60d), (peds, 60d)], new[] { urgent, ward, peds }.Select(code =>
            (code, (request.Tasks.Single(task => task.TaskId == code).Deadline!.Value - created[code]).TotalMinutes)));
        Assert.All(request.Tasks, task => Assert.Equal((null, null), (task.Earliest, task.RobotId)));

        // The floor goes on by itself: the robot leaves with all three, one stop per department.
        await oper.PostAsync("/dispatch/resume");
        await api.DispatchAsync();
        var left = await api.DbAsync(db => db.DispatchPlans.Include(value => value.Trips).ThenInclude(trip => trip.Stops).SingleAsync());
        Assert.Equal((DispatchPlanStatus.Released, DispatchPlanSource.Ai, 4), (left.Status, left.Source, left.Trips.Single().Stops.Count));
        Assert.Contains((await oper.GetAsync("/events")).Body!["items"]!.AsArray(), line => line!["text"]!.ToString().EndsWith("3 ngăn, giao 3 khoa (AI chọn)", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_AI_is_told_about_appointments_chosen_robots_and_robots_that_are_back_soon()
    {
        api.Clock.SetLocal(9, 0);
        try
        {
            var (later, given, held) = (await AddAsync(), await AddAsync(department: "F2-WARD-A"), await AddAsync());
            Assert.Equal(200, (await oper.PutAsync($"/tasks/{later}", new { quantity = 5, priority = "NORMAL", deadline = "10:00", note = "" })).Status);
            Assert.Equal(200, (await oper.PatchAsync($"/dispatch/tasks/{given}", new { robotId = "MED-02" })).Status);
            Assert.Equal(200, (await oper.PatchAsync($"/dispatch/tasks/{held}", new { hold = true })).Status);
            await api.DbAsync(db => db.Robots.Where(robot => robot.RobotCode == "MED-02").ExecuteUpdateAsync(set => set.SetProperty(robot => robot.State, RobotState.Charging).SetProperty(robot => robot.Battery, 65)));
            AnswerAllTo("MED-02");
            var board = await ChosenAsync();

            var request = api.Ai.Requests.Single();
            Assert.Equal(new[] { later, given }.Order(), request.Tasks.Select(task => task.TaskId).Order());
            var (appointment, chosen) = (request.Tasks.Single(task => task.TaskId == later), request.Tasks.Single(task => task.TaskId == given));
            Assert.Equal((TimeSpan.FromMinutes(10), null), (appointment.Deadline!.Value - appointment.Earliest!.Value, appointment.RobotId));
            Assert.Equal((null, "MED-02"), (chosen.Earliest, chosen.RobotId));
            var charging = request.Robots.Single(robot => robot.RobotId == "MED-02");
            Assert.Equal(95, charging.Battery);
            Assert.InRange((charging.AvailableAt!.Value - request.Now).TotalSeconds, 29, 31);
            Assert.Null(request.Robots.Single(robot => robot.RobotId == "MED-01").AvailableAt);
            // An answer that meets an appointment an hour too early breaks a rule: the fallback chooses.
            Assert.Equal(("FALLBACK", 1), (board["source"]!.ToString(), await OpenAiDownAsync()));
            Assert.Equal([given], Ids(board["next"]![0]!["tasks"]));
        }
        finally { api.Clock.Offset = TimeSpan.Zero; }
    }

    [Fact]
    public async Task An_urgent_order_that_comes_in_while_the_AI_answers_leaves_with_the_same_robot()
    {
        var first = await AddAsync();
        AnswerAllTo("MED-01");
        var answer = api.Ai.Answer; string? late = null;
        api.Ai.Answer = request =>
        {
            // A colleague types an urgent order while the AI is still thinking about the ones before it.
            late ??= Task.Run(() => AddAsync(priority: "URGENT", department: "F2-WARD-A")).GetAwaiter().GetResult();
            return answer(request);
        };
        await api.DispatchAsync();
        Assert.Equal(2, api.Ai.Requests.Count);
        var trip = await api.DbAsync(db => db.Trips.Include(value => value.Missions).SingleAsync());
        Assert.Equal(new[] { first, late! }.Order(), trip.Missions.Select(mission => mission.MissionCode).Order());
    }

    [Fact]
    public async Task Normal_orders_that_never_stop_coming_do_not_keep_a_robot_at_home()
    {
        await AddAsync();
        AnswerAllTo("MED-01");
        var answer = api.Ai.Answer;
        api.Ai.Answer = request =>
        {
            Task.Run(() => AddAsync(department: "F2-WARD-A")).GetAwaiter().GetResult();
            return request.Robots.Any(robot => robot.RobotId == "MED-01") ? answer(request) : new AiPlanReply([], null);
        };
        await api.DispatchAsync();
        Assert.Equal(1, await api.DbAsync(db => db.Trips.CountAsync()));
    }

    [Fact]
    public async Task When_the_AI_goes_down_robots_still_leave_with_what_the_rules_choose()
    {
        api.Ai.Enabled = true;
        var code = await AddAsync();
        await api.DispatchAsync();
        Assert.Equal("ASSIGNED", (await oper.GetAsync($"/tasks/{code}")).Text("status"));
        Assert.Equal(DispatchPlanSource.Fallback, await api.DbAsync(db => db.DispatchPlans.Select(plan => plan.Source).SingleAsync()));
        Assert.Equal(1, await OpenAiDownAsync());
    }

    [Fact]
    public async Task An_AI_plan_the_battery_does_not_last_for_is_not_used()
    {
        await AddAsync(department: "F2-PEDS");
        await api.DbAsync(db => db.Robots.Where(robot => robot.RobotCode == "MED-01").ExecuteUpdateAsync(set => set.SetProperty(robot => robot.Battery, 24)));
        AnswerAllTo("MED-01");
        var plan = await ChosenAsync();
        Assert.Equal("FALLBACK", plan["source"]!.ToString());
        Assert.Equal(["MED-02"], Robots(plan));
        Assert.Equal(24, api.Ai.Requests.Single().Robots.Single(robot => robot.RobotId == "MED-01").Battery);
    }

    [Fact]
    public async Task An_AI_that_does_not_answer_gives_the_fallback_and_one_AI_DOWN_incident()
    {
        await AddAsync();
        api.Ai.Enabled = true;
        Assert.Equal("FALLBACK", (await ChosenAsync())["source"]!.ToString());
        Assert.Equal("FALLBACK", (await ChosenAsync())["source"]!.ToString());
        Assert.Equal(2, api.Ai.Requests.Count);
        Assert.Equal(1, await OpenAiDownAsync());

        AnswerAllTo("MED-01");
        Assert.Equal("AI", (await ChosenAsync())["source"]!.ToString());
        // The AI answered again: the incident closes on its own, with a line in its timeline (closeInc of engine.js).
        Assert.Equal(0, await OpenAiDownAsync());
        var alert = await api.DbAsync(db => db.Alerts.Include(value => value.TimelineEntries).SingleAsync(value => value.AlertType == "AI_DOWN"));
        Assert.Equal(IncidentPhase.Done, alert.Phase);
        Assert.NotNull(alert.AutoResolvedAt);
        Assert.Null(alert.ResolvedByUserId);
        Assert.Contains(alert.TimelineEntries, entry => entry.Note != null && entry.Note.StartsWith("AI dispatcher phản hồi lại"));

        api.Ai.Answer = _ => null;
        Assert.Equal("FALLBACK", (await ChosenAsync())["source"]!.ToString());
        Assert.Equal(1, await OpenAiDownAsync());
    }

    [Fact]
    public async Task An_AI_plan_breaking_BR10_is_not_used()
    {
        await AddAsync(priority: "URGENT");
        await AddAsync(item: "XN-MAU", department: "F2-LAB");
        AnswerAllTo("MED-01");
        var plan = await ChosenAsync();
        Assert.Equal("FALLBACK", plan["source"]!.ToString());
        Assert.Equal(1, await OpenAiDownAsync());
        Assert.All(plan["next"]!.AsArray(), trip => Assert.Single(Ids(trip!["tasks"])));
    }

    [Fact]
    public async Task An_AI_plan_with_a_mission_twice_is_not_used()
    {
        await AddAsync();
        (api.Ai.Enabled, api.Ai.Answer) = (true, request => new AiPlanReply(
            [FakeAiScheduler.Trip("MED-01", "F2-PHARM", request.Tasks), FakeAiScheduler.Trip("MED-02", "F2-PHARM", request.Tasks)], null));
        Assert.Equal("FALLBACK", (await ChosenAsync())["source"]!.ToString());
        Assert.Equal(1, await OpenAiDownAsync());
    }

    [Fact]
    public async Task Without_an_AI_address_the_fallback_plans_without_an_incident()
    {
        await AddAsync();
        Assert.Equal("FALLBACK", (await ChosenAsync())["source"]!.ToString());
        Assert.Empty(api.Ai.Requests);
        Assert.Equal(0, await OpenAiDownAsync());
    }
}

/// <summary>The HTTP side of the AI scheduler (contracts/ai-api.md): every failure is a null answer.</summary>
public sealed class HttpAiSchedulerTests
{
    private static readonly AiPlanRequest Request = new(new DateTime(2026, 12, 5, 1, 0, 0, DateTimeKind.Utc),
        new AiPlanConfig(new Dictionary<string, double> { ["NORMAL"] = 1, ["URGENT"] = 6 }, 300, 0.005, 60, 20),
        [new AiPlanRobot("MED-01", "MED_CART", "F2-CS-PH", 1, 4, 90)], [],
        [new AiPlanTask("NV-0001", "URGENT", "MED_CART", "F2-PHARM", "F2-ICU", 1, null)],
        new Dictionary<string, Dictionary<string, double>> { ["F2-CS-PH"] = new() { ["F2-PHARM"] = 7.2 } });

    private static (HttpAiScheduler Scheduler, Handler Handler, DevelopmentFixtureState State) Make(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> answer,
        string? baseUrl = "http://ai.test", double timeout = 5)
    {
        var handler = new Handler(answer);
        var state = new DevelopmentFixtureState();
        var scheduler = new HttpAiScheduler(new HttpClient(handler), Options.Create(new AiOptions { BaseUrl = baseUrl, TimeoutSeconds = timeout }), state, NullLogger<HttpAiScheduler>.Instance);
        return (scheduler, handler, state);
    }

    private static Task<HttpResponseMessage> Json(string body, HttpStatusCode status = HttpStatusCode.OK) =>
        Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") });

    [Fact]
    public async Task The_plan_is_posted_and_read_in_the_contract_shape()
    {
        var (scheduler, handler, _) = Make((_, _) => Json("""
            {"plans":[{"robotId":"MED-01","taskIds":["NV-0001"],"stops":[{"seq":1,"nodeId":"F2-PHARM","action":"PICKUP","taskIds":["NV-0001"]},
              {"seq":2,"nodeId":"F2-ICU","action":"DELIVER","taskIds":["NV-0001"]}],"distanceM":80.5,"cost":{"late":0,"sum":3.2}}],
             "unassigned":[],"score":{"draft":{"late":0,"sum":3.2},"final":{"late":0,"sum":3.2}},"meta":{"algorithm":"greedy","elapsedMs":2.5}}
            """), baseUrl: "http://ai.test/");
        var reply = await scheduler.PlanAsync(Request);

        Assert.Equal(("MED-01", "DELIVER", 2.5), (reply!.Plans![0].RobotId, reply.Plans[0].Stops[1].Action, reply.Meta!.ElapsedMs));
        Assert.Equal("http://ai.test/plan", handler.Uri!.ToString());
        var sent = JsonNode.Parse(handler.Body!)!;
        Assert.Equal(6, (double)sent["config"]!["priorityWeight"]!["URGENT"]!);
        Assert.Equal((true, false), ((bool)sent["config"]!["onePickupPerTrip"]!, (bool)sent["config"]!["pickupOneAtATime"]!));
        Assert.Equal("F2-CS-PH", sent["robots"]![0]!["node"]!.ToString());
        Assert.Empty(sent["busyRobots"]!.AsArray());
        Assert.False(sent["tasks"]![0]!.AsObject().ContainsKey("deadline"));
        Assert.False(sent["robots"]![0]!.AsObject().ContainsKey("availableAt"));
    }

    [Fact]
    public async Task Errors_and_unreadable_answers_give_null()
    {
        Assert.Null(await Make((_, _) => Json("{\"error\":\"x\"}", HttpStatusCode.InternalServerError)).Scheduler.PlanAsync(Request));
        Assert.Null(await Make((_, _) => Json("{\"error\":\"x\"}", HttpStatusCode.BadRequest)).Scheduler.PlanAsync(Request));
        Assert.Null(await Make((_, _) => Json("not json")).Scheduler.PlanAsync(Request));
        Assert.Null(await Make((_, _) => Json("{}")).Scheduler.PlanAsync(Request));
        Assert.Null(await Make((_, _) => throw new HttpRequestException("connection refused")).Scheduler.PlanAsync(Request));
    }

    [Fact]
    public async Task A_slow_AI_gives_null_after_the_timeout()
    {
        var (scheduler, _, _) = Make(async (_, ct) => { await Task.Delay(Timeout.Infinite, ct); return new HttpResponseMessage(); }, timeout: 0.3);
        var started = DateTime.UtcNow;
        Assert.Null(await scheduler.PlanAsync(Request));
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(3));
    }

    [Fact]
    public async Task AiDown_of_dev_state_and_a_missing_address_never_call()
    {
        var (scheduler, handler, state) = Make((_, _) => Json("{\"plans\":[]}"));
        state.Update(new DevelopmentStatePatch { AiDown = true });
        Assert.Null(await scheduler.PlanAsync(Request));
        Assert.Null(handler.Uri);
        state.Update(new DevelopmentStatePatch { AiDown = false });
        Assert.NotNull(await scheduler.PlanAsync(Request));

        var (off, offHandler, _) = Make((_, _) => Json("{\"plans\":[]}"), baseUrl: " ");
        Assert.False(off.Enabled);
        Assert.Null(await off.PlanAsync(Request));
        Assert.Null(offHandler.Uri);
    }

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> answer) : HttpMessageHandler
    {
        public Uri? Uri { get; private set; }
        public string? Body { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Uri = request.RequestUri;
            Body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            return await answer(request, cancellationToken);
        }
    }
}
