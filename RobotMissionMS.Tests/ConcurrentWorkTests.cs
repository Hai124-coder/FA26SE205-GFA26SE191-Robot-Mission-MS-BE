using Microsoft.EntityFrameworkCore;
using Npgsql;
using RobotMissionMS.Business.Features.Incidents.DTOs;
using RobotMissionMS.Business.Features.Incidents.Services;
using RobotMissionMS.DataAccess.Entities;
using RobotMissionMS.DataAccess.Enums;
using RobotMissionMS.DataAccess.Persistence;
using Xunit;

namespace RobotMissionMS.Tests;

/// <summary>
/// Two floors work at the same moment. PostgreSQL may end one of two SERIALIZABLE transactions that ran together; that work is done again,
/// so nobody is told "the data was changed by somebody else" for what happens on another floor.
/// </summary>
[Collection("api")]
public sealed class ConcurrentWorkTests(ApiFixture api) : IAsyncLifetime
{
    private const int Rounds = 10;
    private ApiClient floor2 = null!, floor3 = null!;

    public async Task InitializeAsync()
    {
        await api.ClearOperationsAsync();
        (floor2, floor3) = (await api.LoginAsync("Operator1"), await api.LoginAsync("Operator2"));
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private static async Task<string> AddAsync(ApiClient oper, string department)
    {
        var created = await oper.PostAsync("/requests", new { department, itemCode = "TH-NORA", quantity = "2", priority = "NORMAL" });
        Assert.Equal(201, created.Status);
        return created.Body!["tasks"]![0]!["id"]!.ToString();
    }

    private static Task<ApiReply[]> TogetherAsync(params Func<Task<ApiReply>>[] work) => Task.WhenAll(work.Select(Task.Run));

    private static void Accepted(IEnumerable<ApiReply> replies) =>
        Assert.All(replies, reply => Assert.True(reply.Status is 200 or 201, $"{reply.Status} {reply.Text("type")}"));

    private Task<List<string>> DraftFloorsAsync() => api.DbAsync(db => db.DispatchPlans.Where(plan => plan.Status == DispatchPlanStatus.Draft)
        .Select(plan => plan.Zone.Code).OrderBy(code => code).ToListAsync());

    [Fact]
    public async Task Two_floors_plan_at_the_same_moment_and_both_get_their_plan()
    {
        await AddAsync(floor2, "F2-ICU");
        await AddAsync(floor3, "F3-ENT");
        for (var round = 0; round < Rounds; round++)
            Accepted(await TogetherAsync(() => floor2.PostAsync("/plans"), () => floor3.PostAsync("/plans")));
        Assert.Equal(["F2", "F3"], await DraftFloorsAsync());
    }

    [Fact]
    public async Task The_same_floor_planned_twice_at_once_keeps_one_draft()
    {
        await AddAsync(floor2, "F2-ICU");
        for (var round = 0; round < Rounds; round++)
        {
            Accepted(await TogetherAsync(() => floor2.PostAsync("/plans"), () => floor2.PostAsync("/plans")));
            Assert.Equal(["F2"], await DraftFloorsAsync());
        }
    }

    [Fact]
    public async Task Orders_are_changed_and_an_incident_is_handled_while_the_other_floor_plans()
    {
        var (order, other) = (await AddAsync(floor2, "F2-ICU"), await AddAsync(floor3, "F3-ENT"));
        var zone = await api.DbAsync(db => db.Zones.Where(value => value.Code == "F2").Select(value => value.Id).SingleAsync());
        for (var round = 0; round < Rounds; round++)
        {
            var note = $"lần {round}";
            var replies = await TogetherAsync(() => floor3.PostAsync("/plans"),
                () => floor2.PutAsync($"/tasks/{order}", new { quantity = "2", priority = "NORMAL", note }),
                () => floor3.PutAsync($"/tasks/{other}", new { quantity = "2", priority = "NORMAL", note }),
                async () =>
                {
                    var raised = await api.ServiceAsync<IIncidentCommandService, IncidentCommandResult>(service => service.RaiseAsync(
                        new RaiseIncidentRequest { Type = "SCHEDULE_LATE", Alert = true, Proposal = IncidentAction.Notify, ZoneId = zone, Why = note }));
                    return await floor2.PostAsync($"/incidents/{raised.Code}/actions", new { action = "ACCEPT" });
                });
            Accepted(replies);
        }
        // Everything was done once: one incident per round, closed, and the last change of both orders is there.
        Assert.Equal((Rounds, Rounds), await api.DbAsync(async db => (await db.Alerts.CountAsync(), await db.Alerts.CountAsync(alert => alert.Status == AlertStatus.Resolved))));
        Assert.Equal([$"lần {Rounds - 1}"], await api.DbAsync(db => db.Missions.Select(mission => mission.Note).Distinct().ToListAsync()));
    }

    [Fact]
    public Task Work_is_repeated_only_for_a_conflict_and_never_after_it_was_saved() => api.DbAsync(async db =>
    {
        var runs = 0;
        Assert.Equal("done", await db.RetryOnConflictAsync(() => ++runs < 3 ? throw Conflict() : Task.FromResult("done")));
        Assert.Equal(3, runs);

        runs = 0;
        await Assert.ThrowsAsync<InvalidOperationException>(() => db.RetryOnConflictAsync(() =>
        {
            runs++;
            throw new InvalidOperationException();
        }));
        Assert.Equal(1, runs);

        // A step after the commit gives up: what was saved before it is not done a second time.
        var (saved, after) = (0, 0);
        await Assert.ThrowsAsync<PostgresException>(() => db.RetryOnConflictAsync(async () =>
        {
            saved++;
            await db.RetryOnConflictAsync(() =>
            {
                after++;
                throw Conflict();
            });
        }));
        Assert.Equal((1, 6), (saved, after));
    });

    private static PostgresException Conflict() => new("could not serialize access", "ERROR", "ERROR", PostgresErrorCodes.SerializationFailure);
}
