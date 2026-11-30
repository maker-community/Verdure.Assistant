namespace Verdure.Assistant.Bumi;

/// <summary>
/// 运动指令的纯逻辑：方向词转速度向量、限幅、时长限制。
/// </summary>
/// <remarks>
/// 刻意不碰原生 SDK：这些规则可以在没有机器人、没有 aarch64 原生库的机器上直接单测。
/// </remarks>
public static class RobotMotionCommand
{
    /// <summary>语音指令里允许的方向词（英文为主，顺带接受常见中文说法）。</summary>
    public static readonly IReadOnlyList<string> Directions = new[]
    {
        "forward", "backward", "left", "right", "turn_left", "turn_right"
    };

    /// <summary>
    /// 方向词 → 单位速度向量。x 为前后，y 为左右平移，z 为转身。
    /// </summary>
    public static bool TryParseDirection(string? direction, out double x, out double y, out double z)
    {
        x = 0;
        y = 0;
        z = 0;

        switch (direction?.Trim().ToLowerInvariant())
        {
            case "forward":
            case "ahead":
            case "前进":
                x = 1;
                return true;
            case "backward":
            case "back":
            case "后退":
                x = -1;
                return true;
            case "left":
            case "左移":
                y = 1;
                return true;
            case "right":
            case "右移":
                y = -1;
                return true;
            case "turn_left":
            case "left_turn":
            case "左转":
                z = 1;
                return true;
            case "turn_right":
            case "right_turn":
            case "右转":
                z = -1;
                return true;
            default:
                return false;
        }
    }

    /// <summary>
    /// 把速度向量压进安全范围；非有限值（NaN/∞）直接拒绝。
    /// </summary>
    public static bool TryLimitVelocity(
        double x,
        double y,
        double z,
        double maxLinear,
        double maxTurn,
        out double limitedX,
        out double limitedY,
        out double limitedZ)
    {
        limitedX = 0;
        limitedY = 0;
        limitedZ = 0;

        if (!double.IsFinite(x) || !double.IsFinite(y) || !double.IsFinite(z))
        {
            return false;
        }

        var linear = Math.Max(0, maxLinear);
        var turn = Math.Max(0, maxTurn);
        limitedX = Math.Clamp(x, -linear, linear);
        limitedY = Math.Clamp(y, -linear, linear);
        limitedZ = Math.Clamp(z, -turn, turn);
        return true;
    }

    /// <summary>
    /// 把请求时长压进 [0.2 s, maxSeconds]；不信任调用方传入的值。
    /// </summary>
    public static TimeSpan LimitDuration(TimeSpan requested, double maxSeconds)
    {
        var ceiling = Math.Clamp(maxSeconds, 0.2, 60);
        var seconds = Math.Clamp(requested.TotalSeconds, 0.2, ceiling);
        return TimeSpan.FromSeconds(seconds);
    }
}

/// <summary>一次运动请求的结果，<see cref="Message"/> 可以直接念给用户听。</summary>
public readonly record struct MotionOutcome(bool Success, string Message)
{
    public static MotionOutcome Ok(string message) => new(true, message);

    public static MotionOutcome Failed(string message) => new(false, message);
}

/// <summary>Xbox 手柄的一次映射结果。</summary>
public readonly record struct GamepadCommand(bool Active, double X, double Y, double Z)
{
    public static readonly GamepadCommand Idle = new(false, 0, 0, 0);
}

/// <summary>手柄轴/按键 → 速度向量（纯逻辑，可单测）。</summary>
public static class GamepadMapper
{
    private const short AxisMax = 32767;

    /// <summary>先过 deadman 键，再过死区；没按 deadman 就什么都不发。</summary>
    public static GamepadCommand Map(ReadOnlySpan<short> axes, ReadOnlySpan<bool> buttons, BumiGamepadOptions options)
    {
        if (options.DeadmanButton >= 0 &&
            (options.DeadmanButton >= buttons.Length || !buttons[options.DeadmanButton]))
        {
            return GamepadCommand.Idle;
        }

        var forward = Normalize(Read(axes, options.ForwardAxis), options.Deadzone);
        if (options.InvertForward)
        {
            forward = -forward;
        }

        var strafe = Normalize(Read(axes, options.StrafeAxis), options.Deadzone);
        var turn = Normalize(Read(axes, options.TurnAxis), options.Deadzone);

        var maxLinear = Math.Clamp(options.MaxLinear, 0, 0.5);
        var maxTurn = Math.Clamp(options.MaxTurn, 0, 0.6);

        // 摇杆向右推是正值，而 PublishCmd 的 y 是"左正右负"、z 是"左转正/右转负"，所以这两个轴都取反。
        return new GamepadCommand(
            true,
            forward * maxLinear,
            -strafe * maxLinear,
            -turn * maxTurn);
    }

    private static short Read(ReadOnlySpan<short> axes, int index) => index >= 0 && index < axes.Length ? axes[index] : (short)0;

    /// <summary>归一到 [-1, 1] 并去掉死区（死区外的值重新拉伸到 0–1，避免起手一跳）。</summary>
    private static double Normalize(short value, double deadzone)
    {
        var normalized = value / (double)AxisMax;
        var dead = Math.Clamp(deadzone, 0, 0.9);
        var magnitude = Math.Abs(normalized);
        if (magnitude <= dead)
        {
            return 0;
        }

        var scaled = (magnitude - dead) / (1 - dead);
        return Math.Sign(normalized) * Math.Clamp(scaled, 0, 1);
    }
}
