// Checks the in-memory robot state and the frontend projection. Uses no database and no broker.
using RobotMissionMS.Api.Contracts;
using RobotMissionMS.Api.Mqtt;
using RobotMissionMS.Business.Features.Robots.DTOs;

var clock = new ManualClock(new DateTimeOffset(2026, 11, 30, 3, 0, 0, TimeSpan.Zero));
var store = new RobotLiveStore(clock);
var catalog = new RobotLiveCatalog
{
    MapHeights = new Dictionary<string, double> { ["F2"] = 44 },
    LocationNames = new Dictionary<string, string> { ["F2-ICU"] = "Hồi sức tích cực" }
};

// Coordinates: metres (y north) to map pixels, compared with engine.js.
foreach (var (name, x, y, px, py) in new[] { ("F2-PHARM", 11.0, 25.8, 110.0, 182.0), ("F2-STORE", 11, 18.2, 110, 258),
    ("F2-CS-PH", 11, 33, 110, 110), ("F2-CLEAN", 96.8, 22, 968, 220), ("F2-CS-WS", 91, 11, 910, 330), ("B4", 9.7, 22, 97, 220) })
    Check(FrontendMapScale.X(x) == px && FrontendMapScale.Y(y, 44) == py, $"coordinates {name}");

var codes = Enumerable.Range(1, 9).Select(i => $"R-{i:00}").ToList();
store.SetRobots(codes.Select(code => Robot(code)).ToList());

// Heartbeat uses the receive time, not the robot's ts.
Check(Accept(State("R-01", "IDLE", ts: clock.Now.AddSeconds(-40))) == RobotStateAcceptance.Accepted, "old ts accepted");
Check(store.Find("R-01")!.IsConnected && store.Find("R-01")!.LastSeenAt == clock.Now.UtcDateTime, "receive time");
Check(Accept(State("R-01", "MOVING", ts: clock.Now.AddSeconds(-41))) == RobotStateAcceptance.Stale, "reordered state dropped");
Check(Accept(State("X-99", "IDLE")) == RobotStateAcceptance.UnknownRobot, "unknown robot");
clock.Advance(5);
Check(store.MarkStaleOffline(TimeSpan.FromSeconds(5)).Count == 0, "5.0 s is still online");
clock.Advance(0.5);
Check(store.MarkStaleOffline(TimeSpan.FromSeconds(5)).Single().Robot.RobotCode == "R-01", "offline after 5 s");
Check(Accept(State("R-01", "IDLE")) == RobotStateAcceptance.Accepted && store.MarkOffline("R-01") is not null && store.MarkOffline("R-01") is null, "last will once");

// INIT: start-up values are neither shown nor saved, and INIT is repeated every 5 seconds.
Accept(State("R-02", "IDLE", battery: 100, synced: false));
var view = store.Find("R-02")!;
Check(view.Robot.ToFrontendRobot(view, catalog).Battery == 58, "battery from the database until INIT");
Check(store.TakeInit("R-02")?.Battery == 58 && store.TakeInit("R-02") is null, "one INIT per 5 s");
clock.Advance(5);
Check(store.TakeInit("R-02") is not null, "INIT repeated");
Accept(State("R-02", "IDLE", battery: 58, synced: true));
Check(store.TakeInit("R-02") is null, "no INIT after sync");

// Nine robots, one message per second for ten minutes, changing status every 7 seconds.
var rows = codes.ToDictionary(code => code, _ => new List<DateTime>());
for (var second = 0; second < 600; second++)
{
    foreach (var code in codes) Accept(State(code, (second / 7) % 2 == 0 ? "MOVING" : "AT_STOP", stop: 1));
    foreach (var item in store.TakeDue())
    {
        if (item.WriteTelemetry) rows[item.RobotCode].Add(clock.Now.UtcDateTime);
        store.MarkPersisted(item);
    }
    clock.Advance(1);
}
Check(rows.Values.All(list => list.Count is > 10 and <= 21 && list.Zip(list.Skip(1), (a, b) => (b - a).TotalSeconds).All(gap => gap >= 30)),
    "at most one telemetry row per 30 s and robot");
var unchanged = 0;
for (var second = 0; second < 120; second++)
{
    foreach (var code in codes) Accept(State(code, "CHARGING"));
    foreach (var item in store.TakeDue()) { if (second > 40 && item.WriteTelemetry) unchanged++; store.MarkPersisted(item); }
    clock.Advance(1);
}
Check(unchanged == 0, "no telemetry row without a status change");
var due = store.TakeDue().Count;
Accept(State("R-05", "IDLE"));
Check(store.TakeDue().Count == due + 1 && store.TakeDue().Count == due + 1, "an unsaved write stays due");

// Derived events.
store.Accept(State("R-03", "AT_STOP", order: "CH-1", stop: 2), out _, out var derived);
Check(derived is [{ Type: "ARRIVED", OrderId: "CH-1", StopSeq: 2 }], "ARRIVED");
store.Accept(State("R-03", "AT_STOP", order: "CH-1", stop: 2), out _, out derived);
Check(derived.Count == 0, "ARRIVED once");
store.Accept(State("R-03", "RETURNING", order: "CH-1"), out _, out _);
store.Accept(State("R-03", "CHARGING"), out _, out derived);
Check(derived is [{ Type: "RETURNED", OrderId: "CH-1" }], "RETURNED");

// Display state.
foreach (var (db, trip, reported, status, display) in new[]
{
    ("AVAILABLE", null, "MOVING", "ON_TRIP", "moving"), ("AVAILABLE", null, "RETURNING", "AVAILABLE", "returning"),
    ("ON_TRIP", "CH-08", "RETURNING", "ON_TRIP", "returning"), ("ON_TRIP", "CH-08", "IDLE", "ON_TRIP", "idle"),
    ("AVAILABLE", null, "CHARGING", "CHARGING", "charging"), ("ON_TRIP", "CH-1", "ERROR", "ERROR", "fault"),
    ("AVAILABLE", null, "AT_STOP", "ON_TRIP", "stopped"), ("MAINTENANCE", (string?)null, "IDLE", "MAINTENANCE", "maintenance"),
    ("INACTIVE", null, "IDLE", "INACTIVE", "suspended")
})
{
    var robot = Robot("R-04", db, trip);
    var dto = robot.ToFrontendRobot(new RobotLiveView(robot, State("R-04", reported), true, clock.Now.UtcDateTime), catalog);
    Check(dto.Status == status && dto.DisplayState == display && dto is { Home: "F2-CS-PH", HomeName: "Sạc · Phòng thuốc", Slots: 4 }, $"{db}/{reported}");
}
var lost = Robot("R-04");
Check(lost.ToFrontendRobot(new RobotLiveView(lost, State("R-04", "MOVING"), false, clock.Now.UtcDateTime), catalog)
    is { DisplayState: "offline", StateLabel: "Mất kết nối", IsConnected: false }, "offline");
var waiting = lost.ToFrontendRobot(new RobotLiveView(lost, State("R-04", "AT_STOP", stop: 2) with { AtNodeId = "F2-ICU",
    Wait = new RobotWaitMessage(2, "UNLOAD", [1], "WAITING", 100, 180),
    Compartments = [new(1, true, "NV-1"), new(2, false, null)] }, true, clock.Now.UtcDateTime), catalog).Await;
Check(waiting is { Department: "F2-ICU", DepartmentName: "Hồi sức tích cực", SecondsLeft: 100, Timeout: 180 }
    && waiting.Cells is [{ Slot: 1, TaskId: "NV-1", Empty: false }], "await");
Console.WriteLine($"robot-live-state=verified telemetry-rows-in-10-min={string.Join(',', rows.Values.Select(list => list.Count))}");
return;

RobotStateAcceptance Accept(RobotStateMessage state) => store.Accept(state, out _, out _);

RobotStateMessage State(string code, string status, int battery = 80, DateTimeOffset? ts = null, bool? synced = true, string? order = null, int? stop = null) =>
    new(code, ts ?? clock.Now, 9.7, 22, 0, battery, 0.5, status, order, null, stop, Synced: synced);

static RobotListItemResponse Robot(string code, string state = "AVAILABLE", string? trip = null) => new()
{
    Id = Guid.NewGuid(), RobotCode = code, Type = "MED_CART", TypeName = "Xe thuốc", Floor = "F2", FloorName = "Tầng 2", State = state,
    IsConnected = false, Battery = 58, ActiveTripCode = trip, HomeCode = "F2-CS-PH", HomeName = "Sạc · Phòng thuốc", Slots = 4
};

static void Check(bool condition, string what)
{
    if (!condition) throw new InvalidOperationException($"Check failed: {what}");
}

sealed class ManualClock(DateTimeOffset start) : TimeProvider
{
    public DateTimeOffset Now { get; private set; } = start;
    public void Advance(double seconds) => Now = Now.AddSeconds(seconds);
    public override DateTimeOffset GetUtcNow() => Now;
}
