using System.Globalization;
using Microsoft.EntityFrameworkCore;
using RobotMissionMS.DataAccess.Persistence;

namespace RobotMissionMS.Business.Features.Plans.Services;

/// <summary>
/// BR-12: a robot takes a trip only when its battery lasts for the whole way, home included, and still keeps a reserve. The settings are
/// optional (script 029); the defaults are the numbers of the robot: 0.15 % per metre, and under 15 % it reports a low battery (BR-41).
/// </summary>
public readonly record struct TripBattery(double PercentPerMeter, double ReservePercent)
{
    private const string PerMeterKey = "Battery.TripPercentPerMeter", ReserveKey = "Battery.TripReservePercent";
    public static readonly string[] Keys = [PerMeterKey, ReserveKey];

    public static async Task<TripBattery> LoadAsync(RobotMissionDbContext db, CancellationToken ct) =>
        Read(await db.SystemSettings.AsNoTracking().Where(setting => Keys.Contains(setting.Key)).ToDictionaryAsync(setting => setting.Key, setting => setting.Value, ct));

    public static TripBattery Read(IReadOnlyDictionary<string, string> values)
    {
        return new TripBattery(Number(PerMeterKey, 0.15), Number(ReserveKey, 15));
        double Number(string key, double fallback) => values.TryGetValue(key, out var text)
            && double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && value is >= 0 and <= 100 ? value : fallback;
    }

    /// <summary>Battery needed at the start. The AI gets distances rounded to centimetres, so its answer may be under by a hair.</summary>
    public int Needed(double distanceM) => (int)Math.Ceiling(distanceM * PercentPerMeter + ReservePercent - 0.05);
    public bool Lasts(int battery, double distanceM) => battery >= Needed(distanceM);
}
