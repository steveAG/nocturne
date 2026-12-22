using FluentAssertions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.API.Mcp.Tools;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.API.Tests.Mcp;

public class ProfileToolsTests
{
    private static async Task<IReadOnlyList<ProfileSettings>> ReadAsync(ActiveProfileSchedules profile)
    {
        var schedules = new Mock<IActiveProfileSchedulesService>();
        schedules
            .Setup(s => s.GetForRangeAsync(It.IsAny<long>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([profile]);

        return await new ProfileTools(schedules.Object, new FakeTimeProvider()).GetTherapyProfile(CancellationToken.None);
    }

    private static ActiveProfileSchedules Profile(double? percentage, double? timeshift, bool applied) => new()
    {
        ProfileName = "Default",
        Share = 1,
        Percentage = percentage,
        TimeshiftHours = timeshift,
        AdjustmentApplied = applied,
        Basal = [new ScheduleEntry { Time = "00:00", Value = 0.8 }],
    };

    [Fact]
    public async Task A_percentage_switch_the_schedules_do_not_include_is_named_beside_the_base_values()
    {
        var settings = (await ReadAsync(Profile(percentage: 120, timeshift: 1, applied: false))).Single();

        settings.BasalUnitsPerHour.Should().ContainSingle().Which.Value.Should().Be(0.8);
        settings.Adjustment.Should().Be(new ProfileAdjustment(120, 1, AlreadyInSchedules: false));
    }

    [Fact]
    public async Task An_adjustment_the_schedules_already_include_is_marked_as_applied()
    {
        var settings = (await ReadAsync(Profile(percentage: 80, timeshift: null, applied: true))).Single();

        settings.Adjustment.Should().Be(new ProfileAdjustment(80, null, AlreadyInSchedules: true));
    }

    [Fact]
    public async Task A_profile_nothing_adjusts_has_no_adjustment()
    {
        (await ReadAsync(Profile(percentage: null, timeshift: null, applied: false))).Single().Adjustment.Should().BeNull();
    }
}
