using Verdure.Assistant.Bumi;
using Xunit;

namespace Verdure.Assistant.Bumi.Tests;

public class RobotMotionCommandTests
{
    [Theory]
    [InlineData("forward", 1, 0, 0)]
    [InlineData("backward", -1, 0, 0)]
    [InlineData("left", 0, 1, 0)]
    [InlineData("right", 0, -1, 0)]
    [InlineData("turn_left", 0, 0, 1)]
    [InlineData("turn_right", 0, 0, -1)]
    [InlineData("  Forward ", 1, 0, 0)]
    [InlineData("前进", 1, 0, 0)]
    public void Parses_direction_words(string word, double x, double y, double z)
    {
        Assert.True(RobotMotionCommand.TryParseDirection(word, out var actualX, out var actualY, out var actualZ));
        Assert.Equal(x, actualX);
        Assert.Equal(y, actualY);
        Assert.Equal(z, actualZ);
    }

    [Theory]
    [InlineData("")]
    [InlineData("sideways")]
    [InlineData(null)]
    public void Rejects_unknown_directions(string? word)
    {
        Assert.False(RobotMotionCommand.TryParseDirection(word, out var x, out var y, out var z));
        Assert.Equal(0, x + y + z);
    }

    [Fact]
    public void Clamps_each_axis_to_its_own_limit()
    {
        Assert.True(RobotMotionCommand.TryLimitVelocity(3, -3, 3, 0.25, 0.4, out var x, out var y, out var z));
        Assert.Equal(0.25, x);
        Assert.Equal(-0.25, y);
        Assert.Equal(0.4, z);
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    public void Rejects_non_finite_velocities(double value)
    {
        Assert.False(RobotMotionCommand.TryLimitVelocity(value, 0, 0, 0.25, 0.4, out _, out _, out _));
    }

    [Fact]
    public void Caps_duration_at_the_ceiling()
    {
        Assert.Equal(TimeSpan.FromSeconds(3), RobotMotionCommand.LimitDuration(TimeSpan.FromSeconds(30), 3));
    }

    [Fact]
    public void Keeps_duration_under_the_ceiling()
    {
        Assert.Equal(TimeSpan.FromSeconds(1.2), RobotMotionCommand.LimitDuration(TimeSpan.FromSeconds(1.2), 3));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public void Raises_zero_or_negative_duration_to_the_floor(double seconds)
    {
        Assert.Equal(TimeSpan.FromSeconds(0.2), RobotMotionCommand.LimitDuration(TimeSpan.FromSeconds(seconds), 3));
    }
}
