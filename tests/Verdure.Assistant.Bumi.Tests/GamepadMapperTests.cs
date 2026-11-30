using Verdure.Assistant.Bumi;
using Xunit;

namespace Verdure.Assistant.Bumi.Tests;

public class GamepadMapperTests
{
    private static BumiGamepadOptions Options() => new()
    {
        DeadmanButton = 5,
        ForwardAxis = 1,
        StrafeAxis = 0,
        TurnAxis = 2,
        InvertForward = true,
        Deadzone = 0.15,
        MaxLinear = 0.2,
        MaxTurn = 0.3,
    };

    private static (short[] Axes, bool[] Buttons) State(short forward = 0, short strafe = 0, short turn = 0, bool deadman = false)
    {
        var axes = new short[8];
        axes[0] = strafe;
        axes[1] = forward;
        axes[2] = turn;

        var buttons = new bool[16];
        buttons[5] = deadman;
        return (axes, buttons);
    }

    [Fact]
    public void Does_nothing_while_the_deadman_button_is_released()
    {
        var (axes, buttons) = State(forward: short.MaxValue, deadman: false);
        var command = GamepadMapper.Map(axes, buttons, Options());

        Assert.False(command.Active);
        Assert.Equal(0, command.X);
    }

    [Fact]
    public void Neutral_sticks_stay_still_even_with_the_deadman_held()
    {
        var (axes, buttons) = State(deadman: true);
        var command = GamepadMapper.Map(axes, buttons, Options());

        Assert.True(command.Active);
        Assert.Equal(0, command.X);
        Assert.Equal(0, command.Y);
        Assert.Equal(0, command.Z);
    }

    [Fact]
    public void Stick_pushed_up_drives_forward_because_the_axis_is_inverted()
    {
        // 手柄向上推是负值。
        var (axes, buttons) = State(forward: short.MinValue, deadman: true);
        var command = GamepadMapper.Map(axes, buttons, Options());

        Assert.Equal(0.2, command.X, precision: 3);
    }

    [Fact]
    public void Stick_pushed_down_drives_backward()
    {
        var (axes, buttons) = State(forward: short.MaxValue, deadman: true);
        var command = GamepadMapper.Map(axes, buttons, Options());

        Assert.Equal(-0.2, command.X, precision: 3);
    }

    [Fact]
    public void Strafe_and_turn_use_their_own_axes_and_limits()
    {
        var (axes, buttons) = State(strafe: short.MaxValue, turn: short.MaxValue, deadman: true);
        var command = GamepadMapper.Map(axes, buttons, Options());

        Assert.Equal(-0.2, command.Y, precision: 3); // 右推 = 右侧平移
        Assert.Equal(-0.3, command.Z, precision: 3); // 右推 = 右转
    }

    [Fact]
    public void Values_inside_the_deadzone_are_treated_as_center()
    {
        var (axes, buttons) = State(forward: 3000, strafe: -3000, deadman: true);
        var command = GamepadMapper.Map(axes, buttons, Options());

        Assert.Equal(0, command.X);
        Assert.Equal(0, command.Y);
    }

    [Fact]
    public void Missing_axis_indices_are_treated_as_center()
    {
        var options = Options();
        options.TurnAxis = 9;

        var (axes, buttons) = State(forward: short.MinValue, deadman: true);
        var command = GamepadMapper.Map(axes, buttons, options);

        Assert.Equal(0, command.Z);
        Assert.Equal(0.2, command.X, precision: 3);
    }

    [Fact]
    public void Out_of_range_limits_are_clamped_to_the_hard_caps()
    {
        var options = Options();
        options.MaxLinear = 5;
        options.MaxTurn = 5;

        var (axes, buttons) = State(forward: short.MinValue, turn: short.MaxValue, deadman: true);
        var command = GamepadMapper.Map(axes, buttons, options);

        Assert.Equal(0.5, command.X, precision: 3);
        Assert.Equal(-0.6, command.Z, precision: 3);
    }
}
