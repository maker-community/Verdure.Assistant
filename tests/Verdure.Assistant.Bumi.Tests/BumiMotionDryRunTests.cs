using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Verdure.Assistant.Bumi;
using Xunit;

namespace Verdure.Assistant.Bumi.Tests;

public class BumiMotionDryRunTests
{
    private static BumiMotionService Create(bool enabled, bool dryRun)
    {
        var media = new BumiMediaSession(
            Options.Create(new BumiAudioOptions { DdsConfigPath = "config/dds.xml" }),
            NullLogger<BumiMediaSession>.Instance);

        return new BumiMotionService(
            media,
            Options.Create(new BumiMotionOptions { Enabled = enabled, DryRun = dryRun }),
            NullLogger<BumiMotionService>.Instance);
    }

    [Fact]
    public async Task Dry_run_accepts_a_command_without_touching_the_robot()
    {
        var motion = Create(enabled: false, dryRun: true);

        var outcome = await motion.MoveAsync(0.2, 0, 0, TimeSpan.FromSeconds(1));

        Assert.True(outcome.Success);
        Assert.Contains("模拟", outcome.Message);
        Assert.False(motion.Status.Moving);
        Assert.True(motion.Status.DryRun);
        Assert.Equal(0.2, motion.Status.X, precision: 3);
    }

    [Fact]
    public async Task Disabled_without_dry_run_still_refuses()
    {
        var motion = Create(enabled: false, dryRun: false);

        var outcome = await motion.MoveAsync(0.2, 0, 0, TimeSpan.FromSeconds(1));

        Assert.False(outcome.Success);
        Assert.Contains("禁用", outcome.Message);
        Assert.False(motion.Status.DryRun);
    }

    [Fact]
    public void Hold_is_accepted_in_dry_run()
    {
        var motion = Create(enabled: false, dryRun: true);

        var outcome = motion.Hold(0.1, 0, 0.2);

        Assert.True(outcome.Success);
        Assert.False(motion.Status.Moving);
    }

    [Fact]
    public async Task Dry_run_still_clamps_the_requested_speed()
    {
        var motion = Create(enabled: false, dryRun: true);

        await motion.MoveAsync(5, -5, 5, TimeSpan.FromSeconds(30));

        Assert.Equal(0.25, motion.Status.X, precision: 3);
        Assert.Equal(-0.25, motion.Status.Y, precision: 3);
        Assert.Equal(0.35, motion.Status.Z, precision: 3);
    }
}
