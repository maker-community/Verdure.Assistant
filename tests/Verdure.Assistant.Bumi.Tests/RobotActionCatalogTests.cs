using Noetix.Sdk.Bumi;
using Verdure.Assistant.Bumi;
using Xunit;

namespace Verdure.Assistant.Bumi.Tests;

public class RobotActionCatalogTests
{
    [Theory]
    [InlineData("swing", ControlCmd.Swing)]
    [InlineData("wave", ControlCmd.Swing)]
    [InlineData("cheer", ControlCmd.Cheer)]
    [InlineData("shake", ControlCmd.Shake)]
    [InlineData("tear", ControlCmd.Tear)]
    [InlineData("挥手", ControlCmd.Swing)]
    [InlineData("欢呼", ControlCmd.Cheer)]
    [InlineData("握手", ControlCmd.Shake)]
    public void Parses_allowed_action_names(string name, ControlCmd expected)
    {
        Assert.True(RobotActionCatalog.TryParse(name, out var actual));
        Assert.Equal(expected, actual);
    }

    [Theory]
    [InlineData("dance")]
    [InlineData("fall_to_stand")]
    [InlineData("start")]
    [InlineData("")]
    [InlineData(null)]
    public void Rejects_actions_outside_the_safe_catalog(string? name)
    {
        Assert.False(RobotActionCatalog.TryParse(name, out var action));
        Assert.Equal(ControlCmd.Default, action);
    }
}

public class GamepadActionTests
{
    [Theory]
    [InlineData("A", 0)]
    [InlineData("b", 1)]
    [InlineData("X", 2)]
    [InlineData("y", 3)]
    [InlineData("RB", 5)]
    [InlineData("7", 7)]
    public void Resolves_button_names(string key, int expected)
    {
        Assert.True(GamepadActions.TryResolveButton(key, out var index));
        Assert.Equal(expected, index);
    }

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("nope")]
    public void Rejects_unknown_button_names(string? key)
    {
        Assert.False(GamepadActions.TryResolveButton(key, out _));
    }

    private static bool[] Pressed(params int[] indices)
    {
        var buttons = new bool[16];
        foreach (var index in indices)
        {
            buttons[index] = true;
        }

        return buttons;
    }

    private static readonly GamepadCommand Centered = new(true, 0, 0, 0);

    [Fact]
    public void Fires_on_the_press_edge_with_the_deadman_held()
    {
        var previous = Pressed(5);
        var current = Pressed(5, 0);

        Assert.True(GamepadActions.ShouldFire(previous, current, 0, deadmanHeld: true, Centered, 9999, 3000));
    }

    [Fact]
    public void Does_not_fire_while_the_button_stays_held()
    {
        var previous = Pressed(5, 0);
        var current = Pressed(5, 0);

        Assert.False(GamepadActions.ShouldFire(previous, current, 0, deadmanHeld: true, Centered, 9999, 3000));
    }

    [Fact]
    public void Does_not_fire_without_the_deadman()
    {
        Assert.False(GamepadActions.ShouldFire(
            Pressed(0), Pressed(0, 1), 1, deadmanHeld: false, Centered, 9999, 3000));
    }

    [Fact]
    public void Does_not_fire_during_the_cooldown()
    {
        Assert.False(GamepadActions.ShouldFire(
            Pressed(5), Pressed(5, 0), 0, deadmanHeld: true, Centered, sinceLastActionMs: 500, cooldownMs: 3000));
    }

    [Fact]
    public void Does_not_fire_while_a_stick_is_pushed()
    {
        var driving = new GamepadCommand(true, 0.2, 0, 0);

        Assert.False(GamepadActions.ShouldFire(
            Pressed(5), Pressed(5, 0), 0, deadmanHeld: true, driving, 9999, 3000));
    }
}
