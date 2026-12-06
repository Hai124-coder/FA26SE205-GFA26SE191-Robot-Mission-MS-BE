namespace RobotMissionMS.Api.Contracts;

/// <summary>Answer of POST /items, PUT /items/{code} and PATCH /items/{code}/status; active is false after the item was turned off.</summary>
public sealed record FrontendItemUpdated(FrontendItem Item, bool Active, bool Changed);

/// <summary>Answer of PUT and PATCH /mission-types/{type}; schedules is the number of schedules that stop running when the type is turned off.</summary>
public sealed record FrontendMissionTypeUpdated(FrontendMissionType MissionType, bool Changed, int Schedules);

public sealed record FrontendConfigUpdated(FrontendConfig Config, bool Changed);
