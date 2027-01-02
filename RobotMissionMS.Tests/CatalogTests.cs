using System.Text.Json.Nodes;
using Xunit;

namespace RobotMissionMS.Tests;

[Collection("api")]
public sealed class CatalogTests(ApiFixture api)
{
    private static List<string> Values(ApiReply reply, string name) => reply.Body!["items"]!.AsArray().Select(item => item![name]!.ToString()).ToList();
    private static string[] Keys(JsonNode node) => node.AsObject().Select(pair => pair.Key).Order(StringComparer.Ordinal).ToArray();
    private static JsonNode Find(ApiReply reply, string code) => reply.Body!["items"]!.AsArray().Single(item => item!["code"]!.ToString() == code)!;

    [Fact]
    public async Task Floors_and_map_belong_to_the_operator_floor()
    {
        var oper = await api.LoginAsync("Operator2");
        var floors = await oper.GetAsync("/floors");
        Assert.Equal(["F3"], Values(floors, "code"));
        Assert.Equal("Tầng 3", floors.Body!["items"]![0]!["shortName"]!.ToString());
        (await oper.GetAsync("/floors/F2/map")).IsProblem(404, "NOT_FOUND", "Tầng này không còn tồn tại");
        (await oper.GetAsync("/floors/F9/map")).IsProblem(404, "NOT_FOUND", "Tầng này không còn tồn tại");
        var map = await oper.GetAsync("/floors/F3/map");
        Assert.Equal(28, map.Body!["locations"]!.AsArray().Count);
        Assert.Equal(210, (double)map.Body["corridorY"]!);

        var sup = await api.LoginAsync("Supervisor1");
        Assert.Equal(["F2", "F3"], Values(await sup.GetAsync("/floors"), "code"));
        Assert.Equal(200, (await sup.GetAsync("/floors/F2/map")).Status);
    }

    [Fact]
    public async Task Locations_have_the_mock_shape_order_and_are_not_paged()
    {
        var sup = await api.LoginAsync("Supervisor1");
        var all = await sup.GetAsync("/locations");
        Assert.Equal(55, all.Body!["items"]!.AsArray().Count);
        Assert.Equal(["blockers", "charging", "code", "floor", "floorName", "kind", "kindName", "name", "ports", "room", "usedBy", "x", "y"], Keys(all.Body["items"]![0]!));
        var ward = Find(all, "F2-WARD-A");
        Assert.Equal("""{"x":280,"y":50,"w":160,"h":140}""", ward["room"]!.ToJsonString());
        // Stop just inside the door on the corridor side: bottom wall y = 50 + 140, 0.8 m (8 px) in.
        Assert.Equal((360d, 182d), ((double)ward["x"]!, (double)ward["y"]!));
        Assert.Equal("Khoa / phòng nhận", ward["kindName"]!.ToString());
        Assert.Equal("Tầng 2 — Khối Nội", ward["floorName"]!.ToString());
        Assert.Equal(2, (int)Find(all, "F2-CS-PH")["ports"]!);

        var oper = await api.LoginAsync("Operator1");
        Assert.Equal(["F2-WARD-A", "F2-WARD-B", "F2-PEDS", "F2-ICU", "F2-CARD", "F2-LAB", "F2-SURG", "F2-RESP"],
            Values(await oper.GetAsync("/locations?kind=DEPT"), "code"));
        Assert.Empty(Values(await oper.GetAsync("/locations?floor=F3"), "code"));
        Assert.Empty(Values(await oper.GetAsync("/locations?kind=KHONG-CO"), "code"));
    }

    [Fact]
    public async Task Items_and_types_follow_the_frontend_catalogue()
    {
        var oper = await api.LoginAsync("Operator1");
        var items = await oper.GetAsync("/items");
        Assert.Equal(600, (int)items.Body!["maxPerRow"]!);
        Assert.Equal(16, items.Body["items"]!.AsArray().Count);
        Assert.Equal(["TH-PARA", "TH-AMOX", "TH-CEFT", "TH-NACL"], Values(items, "code").Take(4));
        var nacl = Find(items, "TH-NACL");
        Assert.Equal("Khối lượng (≤ 5 kg/ngăn)", nacl["limitedBy"]!.ToString());
        Assert.Equal((8, 0.55m, 4.4m, 88), ((int)nacl["capPerSlot"]!, (decimal)nacl["kg"]!, (decimal)nacl["fullSlotKg"]!, (int)nacl["slotLoadPct"]!));
        Assert.Equal(["XN-MAU", "XN-KHIMAU", "XN-NTIEU"], Values(await oper.GetAsync("/items?missionType=SPECIMEN_TRANSPORT"), "code"));

        var types = await oper.GetAsync("/mission-types");
        Assert.Equal(["MEDICINE_DELIVERY", "SUPPLY_DELIVERY", "SPECIMEN_TRANSPORT", "WASTE_COLLECTION", "CORRIDOR_CLEANING"], Values(types, "code"));
        Assert.Equal("Từ phòng thuốc tới các khoa", Find(types, "MEDICINE_DELIVERY")["description"]!.ToString());
        Assert.Null(Find(types, "WASTE_COLLECTION")["confirmTimeout"]);

        var robots = await oper.GetAsync("/robot-types");
        Assert.Equal(["MED_CART", "SUPPLY_CART", "WASTE_CART", "CLEAN_BOT"], Values(robots, "code"));
        Assert.Equal("L", Find(robots, "CLEAN_BOT")["payloadUnit"]!.ToString());
        Assert.Null(Find(robots, "CLEAN_BOT")["slotSize"]);
        Assert.Equal("40 × 30 × 20 cm", Find(robots, "MED_CART")["slotSize"]!.ToString());
    }

    [Fact]
    public async Task Config_has_the_mock_shape()
    {
        var config = (await (await api.LoginAsync("Operator1")).GetAsync("/config")).Body!;
        Assert.Equal(["beta", "early", "gather", "late", "levels", "lowBat", "priorities", "schedWait", "stopProd", "timeout", "w"], Keys(config));
        Assert.Equal("""{"NORMAL":10,"URGENT":60}""", config["levels"]!.ToJsonString());
        Assert.Equal((60, 20, 15, 4, 0.005m), ((int)config["stopProd"]!, (int)config["lowBat"]!, (int)config["schedWait"]!, (int)config["timeout"]!, (decimal)config["beta"]!));
        Assert.Equal((10, 5, 2, "Khẩn"), ((int)config["early"]!, (int)config["late"]!, config["priorities"]!.AsObject().Count, config["priorities"]!["URGENT"]!.ToString()));
    }

    [Fact]
    public async Task Robots_are_filtered_by_floor_and_ordered_like_the_mock()
    {
        await api.ClearOperationsAsync();
        var oper = await api.LoginAsync("Operator1");
        static List<string> Ids(ApiReply reply) => reply.Body!["robots"]!.AsArray().Select(robot => robot!["id"]!.ToString()).ToList();
        Assert.Equal(["MED-01", "MED-02", "SUP-01", "WASTE-01", "CLEAN-01"], Ids(await oper.GetAsync("/robots")));
        Assert.Empty(Ids(await oper.GetAsync("/robots?floor=F3")));
        Assert.Equal(9, Ids(await (await api.LoginAsync("Supervisor1")).GetAsync("/robots")).Count);
    }

    [Theory]
    [InlineData("/floors"), InlineData("/locations"), InlineData("/items"), InlineData("/mission-types"), InlineData("/robot-types")]
    [InlineData("/config"), InlineData("/robots"), InlineData("/events"), InlineData("/tasks/queue"), InlineData("/imports"), InlineData("/hospital-files")]
    public async Task Every_endpoint_needs_a_session(string path) => (await api.Client().GetAsync(path)).IsProblem(401, "UNAUTHENTICATED");
}
