using Noetix.Sdk.Bumi;

namespace Verdure.Assistant.Bumi;

/// <summary>
/// 允许通过语音/手柄触发的出厂预设动作。
/// </summary>
/// <remarks>
/// 只开放四个"上身为主、执行完自动回到走路模式"的预设（实测 workmode：2→8→2 / 2→9→2 / 2→10→2）。
/// 刻意不开放下面这些：
/// <list type="bullet">
/// <item><see cref="ControlCmd.Start"/>：workmode≠30 时是**使能开关**，误发会让机器人当场失能、瘫倒。</item>
/// <item>舞蹈（<see cref="ControlCmd.Dance"/> 等）：官方安全手册要求平坦不打滑、周围无杂物，且是"盲舞"。</item>
/// <item>倒地起身 / 起身倒地：需要更大的场地，且安全带会干扰。</item>
/// <item>示教：要人力掰关节。</item>
/// </list>
/// 另外没有任何预设动作是"只动手"的：运控是全身平衡策略，发动作时腿一定会参与维持平衡
/// （挥手时踝关节实测约 0.37 rad）。
/// </remarks>
public static class RobotActionCatalog
{
    /// <summary>动作名 → <see cref="ControlCmd"/>。名字同时接受英文与中文。</summary>
    private static readonly Dictionary<string, ControlCmd> Catalog = new(StringComparer.OrdinalIgnoreCase)
    {
        ["swing"] = ControlCmd.Swing,
        ["wave"] = ControlCmd.Swing,
        ["hello"] = ControlCmd.Swing,
        ["打招呼"] = ControlCmd.Swing,
        ["挥手"] = ControlCmd.Swing,
        ["cheer"] = ControlCmd.Cheer,
        ["欢呼"] = ControlCmd.Cheer,
        ["shake"] = ControlCmd.Shake,
        ["handshake"] = ControlCmd.Shake,
        ["握手"] = ControlCmd.Shake,
        ["tear"] = ControlCmd.Tear,
        ["act_cute"] = ControlCmd.Tear,
        ["擦眼泪"] = ControlCmd.Tear,
        ["卖萌"] = ControlCmd.Tear,
    };

    /// <summary>给工具描述用的动作清单。</summary>
    public const string Names = "swing（挥手/打招呼）、cheer（欢呼）、shake（握手）、tear（擦眼泪）";

    public static bool TryParse(string? name, out ControlCmd action)
    {
        action = ControlCmd.Default;
        if (string.IsNullOrWhiteSpace(name) || !Catalog.TryGetValue(name.Trim(), out var parsed))
        {
            return false;
        }

        action = parsed;
        return true;
    }

    /// <summary>是否是本目录允许触发、且在代码里显式放行的预设动作（白名单，不是黑名单）。</summary>
    public static bool IsAllowed(ControlCmd action) =>
        action is ControlCmd.Swing or ControlCmd.Cheer or ControlCmd.Shake or ControlCmd.Tear;

    public static string ToName(ControlCmd action) => action switch
    {
        ControlCmd.Swing => "swing",
        ControlCmd.Cheer => "cheer",
        ControlCmd.Shake => "shake",
        ControlCmd.Tear => "tear",
        _ => action.ToString(),
    };

    /// <summary>预设动作执行完是自动退出并回到走路模式的，这里给出保守的"让 Default 流继续多久"。</summary>
    public static int DefaultStreamMs(ControlCmd action) => action switch
    {
        // 实测三个动作都在同一个 12 s 窗口内完成，取 8 s 足够，且不会把机器人长时间挂在动作模式。
        ControlCmd.Swing or ControlCmd.Shake or ControlCmd.Cheer => 8_000,
        ControlCmd.Tear => 8_000,
        _ => 8_000,
    };
}

/// <summary>
/// 手柄组合键（RB + A/B/X/Y）的纯逻辑：按键名→索引、动作名→<see cref="ControlCmd"/>、是否该触发。
/// </summary>
public static class GamepadActions
{
    /// <summary>Xbox 手柄常见的按键名 → js 按键号。</summary>
    public static bool TryResolveButton(string? key, out int index)
    {
        index = -1;
        if (string.IsNullOrWhiteSpace(key))
        {
            return false;
        }

        var trimmed = key.Trim();
        if (int.TryParse(trimmed, out var numeric))
        {
            index = numeric;
            return numeric >= 0;
        }

        index = trimmed.ToUpperInvariant() switch
        {
            "A" => 0,
            "B" => 1,
            "X" => 2,
            "Y" => 3,
            "LB" => 4,
            "RB" => 5,
            "BACK" => 6,
            "START" => 7,
            "GUIDE" => 8,
            _ => -1,
        };

        return index >= 0;
    }

    /// <summary>
    /// 是否该触发动作。要求：deadman 按住、摇杆基本回中、按键是"刚按下"的边沿、且距上次触发超过冷却时间。
    /// </summary>
    /// <remarks>
    /// 摇杆回中这一条是刻意的：正在用摇杆走的时候顺手按到 A，不应该突然挥起手来。
    /// </remarks>
    public static bool ShouldFire(
        ReadOnlySpan<bool> previousButtons,
        ReadOnlySpan<bool> currentButtons,
        int buttonIndex,
        bool deadmanHeld,
        GamepadCommand command,
        long sinceLastActionMs,
        int cooldownMs,
        double centeredEpsilon = 0.05)
    {
        if (!deadmanHeld || buttonIndex < 0 || buttonIndex >= currentButtons.Length)
        {
            return false;
        }

        if (!currentButtons[buttonIndex])
        {
            return false;
        }

        // 只在"刚按下"那一下触发，按住不会反复发。
        if (buttonIndex < previousButtons.Length && previousButtons[buttonIndex])
        {
            return false;
        }

        if (sinceLastActionMs < cooldownMs)
        {
            return false;
        }

        return Math.Abs(command.X) <= centeredEpsilon &&
               Math.Abs(command.Y) <= centeredEpsilon &&
               Math.Abs(command.Z) <= centeredEpsilon;
    }
}
