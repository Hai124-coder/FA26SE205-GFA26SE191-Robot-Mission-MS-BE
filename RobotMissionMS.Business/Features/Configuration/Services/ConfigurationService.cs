using System.Globalization;
using RobotMissionMS.Business.Features.Configuration.DTOs;
using RobotMissionMS.DataAccess.Repositories.Interfaces;

namespace RobotMissionMS.Business.Features.Configuration.Services;

public sealed class ConfigurationService(IConfigurationRepository repository) : IConfigurationService
{
    private static class Keys
    {
        internal const string MinDispatchBattery = "Battery.MinDispatchPercent";
        internal const string ChargeCompleteBattery = "Battery.ChargeCompletePercent";
        internal const string WarningBattery = "Battery.WarningPercent";
        internal const string CriticalBattery = "Battery.CriticalPercent";
        internal const string PickupLoading = "Pickup.LoadingSeconds";
        internal const string Heartbeat = "Robot.HeartbeatTimeoutSeconds";
        internal const string ScheduleMaxWait = "Schedule.MaxWaitMinutes";
        internal const string NormalPriority = "Queue.NormalPriority";
        internal const string UrgentPriority = "Queue.UrgentPriority";
        internal const string QueueWaitStep = "Queue.WaitStepMinutes";
        internal const string QueueMaxWaitBonus = "Queue.MaxWaitBonus";
        internal const string QueueRedeliveryBonus = "Queue.RedeliveryBonus";
        internal const string SchedulerNormalWeight = "Scheduler.NormalWeight";
        internal const string SchedulerUrgentWeight = "Scheduler.UrgentWeight";
        internal const string SchedulerDistanceBeta = "Scheduler.DistanceBeta";
        internal const string SchedulerGrace = "Scheduler.GraceSeconds";
        internal const string SchedulerEarly = "Scheduler.EarlyMinutes";
        internal const string SchedulerGather = "Scheduler.GatherSeconds";

        internal static readonly string[] All = [MinDispatchBattery, ChargeCompleteBattery, WarningBattery, CriticalBattery,
            PickupLoading, Heartbeat, ScheduleMaxWait, NormalPriority, UrgentPriority, QueueWaitStep,
            QueueMaxWaitBonus, QueueRedeliveryBonus, SchedulerNormalWeight, SchedulerUrgentWeight,
            SchedulerDistanceBeta, SchedulerGrace, SchedulerEarly, SchedulerGather];
    }

    public async Task<ConfigurationResponse> GetAsync(CancellationToken cancellationToken = default) =>
        ToResponse(await repository.GetValuesAsync(Keys.All, cancellationToken));

    private static ConfigurationResponse ToResponse(IReadOnlyDictionary<string, string> values) => new()
    {
        MinDispatchBatteryPercent = GetInt(values, Keys.MinDispatchBattery), ChargeCompleteBatteryPercent = GetInt(values, Keys.ChargeCompleteBattery),
        WarningBatteryPercent = GetInt(values, Keys.WarningBattery), CriticalBatteryPercent = GetInt(values, Keys.CriticalBattery),
        PickupLoadingSeconds = GetInt(values, Keys.PickupLoading), HeartbeatTimeoutSeconds = GetInt(values, Keys.Heartbeat),
        ScheduleMaxWaitMinutes = GetInt(values, Keys.ScheduleMaxWait), NormalPriorityPoints = GetInt(values, Keys.NormalPriority),
        UrgentPriorityPoints = GetInt(values, Keys.UrgentPriority),
        QueueWaitStepMinutes = GetInt(values, Keys.QueueWaitStep), QueueMaxWaitBonus = GetInt(values, Keys.QueueMaxWaitBonus),
        QueueRedeliveryBonus = GetInt(values, Keys.QueueRedeliveryBonus), SchedulerNormalWeight = GetDecimal(values, Keys.SchedulerNormalWeight),
        SchedulerUrgentWeight = GetDecimal(values, Keys.SchedulerUrgentWeight),
        SchedulerDistanceBeta = GetDecimal(values, Keys.SchedulerDistanceBeta), SchedulerGraceSeconds = GetInt(values, Keys.SchedulerGrace),
        SchedulerEarlyMinutes = GetInt(values, Keys.SchedulerEarly), SchedulerGatherSeconds = GetInt(values, Keys.SchedulerGather)
    };

    private static int GetInt(IReadOnlyDictionary<string, string> values, string key) => values.TryGetValue(key, out var value)
        && int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed
        : throw new InvalidOperationException($"Required configuration '{key}' is missing or invalid.");
    private static decimal GetDecimal(IReadOnlyDictionary<string, string> values, string key) => values.TryGetValue(key, out var value)
        && decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed) ? parsed
        : throw new InvalidOperationException($"Required configuration '{key}' is missing or invalid.");
}
