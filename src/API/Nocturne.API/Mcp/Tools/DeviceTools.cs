using System.ComponentModel;
using ModelContextProtocol.Server;
using Nocturne.Core.Contracts.V4.Repositories;

namespace Nocturne.API.Mcp.Tools;

/// <summary>The latest report of the automated insulin delivery system.</summary>
/// <param name="Time">When the system reported, in UTC.</param>
/// <param name="Algorithm">The system, such as Loop or OpenAPS.</param>
/// <param name="InsulinOnBoardUnits">Insulin on board, in units.</param>
/// <param name="CarbsOnBoardGrams">Carbohydrate on board, in grams.</param>
/// <param name="EventualGlucoseMgdl">The glucose the system predicts it will settle at, in mg/dL.</param>
/// <param name="ClosedLoop">Whether the system was adjusting insulin on its own.</param>
/// <param name="EnactedTempBasalUnitsPerHour">The temporary basal rate it last set, in units per hour.</param>
public sealed record LoopStatus(
    DateTimeOffset Time,
    string Algorithm,
    double? InsulinOnBoardUnits,
    double? CarbsOnBoardGrams,
    double? EventualGlucoseMgdl,
    bool? ClosedLoop,
    double? EnactedTempBasalUnitsPerHour);

/// <summary>The latest report of the insulin pump.</summary>
public sealed record PumpStatus(
    DateTimeOffset Time,
    string? Manufacturer,
    string? Model,
    double? ReservoirUnits,
    int? BatteryPercent,
    bool? Suspended,
    bool? Bolusing,
    string? Status,
    double? InsulinOnBoardUnits);

/// <summary>The latest report of the phone or device that uploads data.</summary>
public sealed record UploaderStatus(DateTimeOffset Time, string? Name, int? BatteryPercent, bool? Charging);

/// <summary>The latest reports of the devices that feed the site; each is null when there is none.</summary>
public sealed record DeviceStatus(LoopStatus? Loop, PumpStatus? Pump, UploaderStatus? Uploader);

/// <summary>Tools that read device and loop status.</summary>
[McpServerToolType]
public sealed class DeviceTools(
    IApsSnapshotRepository aps,
    IPumpSnapshotRepository pumps,
    IUploaderSnapshotRepository uploaders)
{
    [McpServerTool(Name = McpToolRegistry.DeviceStatus, Title = "Device status", ReadOnly = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("The latest status reported by the automated insulin delivery system (insulin and carbohydrate on board, predicted glucose, whether it is in closed loop), the insulin pump (reservoir, battery, suspended) and the uploading device (battery). Reports status only and gives no dosing or treatment advice.")]
    public async Task<DeviceStatus> GetDeviceStatus(CancellationToken cancellationToken)
    {
        var loop = (await aps.GetAsync(null, null, null, null, 1, 0, true, cancellationToken)).FirstOrDefault();
        var pump = (await pumps.GetAsync(null, null, null, null, 1, 0, true, cancellationToken)).FirstOrDefault();
        var uploader = (await uploaders.GetAsync(null, null, null, null, 1, 0, true, cancellationToken)).FirstOrDefault();

        return new DeviceStatus(
            loop is null
                ? null
                : new LoopStatus(
                    Utc(loop.Timestamp),
                    loop.AidAlgorithm.ToString(),
                    loop.Iob,
                    loop.Cob,
                    loop.EventualBg,
                    loop.ClosedLoop,
                    loop.EnactedRate),
            pump is null
                ? null
                : new PumpStatus(
                    Utc(pump.Timestamp),
                    pump.Manufacturer,
                    pump.Model,
                    pump.Reservoir,
                    pump.BatteryPercent,
                    pump.Suspended,
                    pump.Bolusing,
                    pump.PumpStatus,
                    pump.Iob),
            uploader is null
                ? null
                : new UploaderStatus(Utc(uploader.Timestamp), uploader.Name, uploader.Battery, uploader.IsCharging));
    }

    private static DateTimeOffset Utc(DateTime timestamp) =>
        new(DateTime.SpecifyKind(timestamp, DateTimeKind.Utc));
}
