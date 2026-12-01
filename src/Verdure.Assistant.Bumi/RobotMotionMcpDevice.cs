using System.Text.Json;
using Microsoft.Extensions.Logging;
using Verdure.Assistant.Core.Services.MCP;

namespace Verdure.Assistant.Bumi;

/// <summary>
/// 把运动能力注册成 MCP 工具（<c>self.robot.*</c>），语音服务端的大模型可以直接调用。
/// </summary>
/// <remarks>
/// 工具名写死成 <c>self.robot.</c> 前缀：基类构造函数里就会调用 <see cref="McpIoTDevice.RegisterTools"/>，
/// 那时 <c>Name</c> 还没赋值。
/// 所有指令都会经过 <see cref="BumiMotionService"/> 的限幅与自动停车；
/// <c>BumiMotion:Enabled=false</c> 时不碰运动 SDK；有模拟配置时返回模拟结果。
/// </remarks>
public sealed class RobotMotionMcpDevice : McpIoTDevice
{
    private const string MotionDisabledMessage =
        "本语音助手服务未启用真实运动控制，本次未向机器人发送运动指令。这不影响语音对话，也不代表机器人不能通过其他方式运动。";

    private readonly BumiMotionService _motion;

    public RobotMotionMcpDevice(McpServer mcpServer, BumiMotionService motion, ILogger<RobotMotionMcpDevice>? logger = null)
        : base(mcpServer, logger)
    {
        _motion = motion;
        DeviceId = "main_robot";
        Name = "Robot";
        Description = "机器人运动控制";
        Type = "robot";

        SetState("enabled", motion.Enabled);
        SetState("moving", false);
        SetState("last_error", string.Empty);
    }

    protected override void RegisterTools()
    {
        _mcpServer.AddTool(
            "self.robot.get_device_status",
            "获取机器人的运动状态：是否启用、是否正在移动、运控 workmode 和最近的错误。",
            new McpPropertyList(),
            _ => Task.FromResult(new McpReturnValue { Value = GetStatusJson() }));

        _mcpServer.AddTool(
            "self.robot.walk",
            "让机器人走一小段路或原地转身，到时间会自动停下。当用户说“往前走一点”“后退”“往左转”“向右走几步”时调用。" +
            "每次最多走 3 秒；用户要更远就连续调用几次。打招呼/挥手/欢呼/握手请用 self.robot.action。" +
            "注意：speed_percent 低于 60 时这台机器人通常只调重心、不会真的迈步，所以正常请用 80~100。",
            new McpPropertyList
            {
                new("direction", McpPropertyType.String, "方向：forward（前进）、backward（后退）、left（左平移）、right（右平移）、turn_left（左转）、turn_right（右转）"),
                new("seconds", 1, 1, 3, "持续时间（秒），默认 1，最多 3"),
                new("speed_percent", 80, 10, 100, "速度百分比（相对服务端配置的安全上限），默认 80；低于 60 可能不迈步"),
            },
            async properties =>
            {
                var direction = ReadString(properties, "direction");
                if (!RobotMotionCommand.TryParseDirection(direction, out var x, out var y, out var z))
                {
                    return new McpReturnValue
                    {
                        Value = $"不认识的方向“{direction}”。可用：{string.Join("、", RobotMotionCommand.Directions)}。"
                    };
                }

                EnsureMotionRequestAllowed();
                var seconds = Math.Clamp(ReadInt(properties, "seconds", 1), 1, 3);
                var speed = Math.Clamp(ReadInt(properties, "speed_percent", 80), 1, 100) / 100.0;

                var outcome = await _motion
                    .MoveAsync(x * speed, y * speed, z * speed, TimeSpan.FromSeconds(seconds))
                    .ConfigureAwait(false);

                return ReportOutcome(outcome, $"本服务已接受移动请求（{direction}），未确认实际位移。");
            });

        _mcpServer.AddTool(
            "self.robot.action",
            "让机器人做一个预设动作。当用户说「打个招呼」「挥挥手」「欢呼一下」「握个手」时调用。" +
            "动作执行完会自动回到走路模式，腿部也会参与平衡。",
            new McpPropertyList
            {
                new("action", McpPropertyType.String, $"动作名：{RobotActionCatalog.Names}"),
            },
            async properties =>
            {
                var name = ReadString(properties, "action");
                if (!RobotActionCatalog.TryParse(name, out var action))
                {
                    return new McpReturnValue
                    {
                        Value = $"不认识的动作“{name}”。可用：{RobotActionCatalog.Names}。"
                    };
                }

                EnsureMotionRequestAllowed();
                var outcome = await _motion.PerformActionAsync(action).ConfigureAwait(false);
                return ReportOutcome(outcome, $"本服务已接受动作请求（{RobotActionCatalog.ToName(action)}），未确认实际执行。");
            });

        _mcpServer.AddTool(
            "self.robot.stop",
            "立刻让机器人停下（发送零速度）。用户说“停下”“别动了”“停”时调用。",
            new McpPropertyList(),
            _ =>
            {
                _motion.Stop("语音指令");
                SetState("moving", false);
                return Task.FromResult<McpReturnValue>("已停止。");
            });
    }

    private void EnsureMotionRequestAllowed()
    {
        if (!_motion.Enabled && !_motion.DryRun)
        {
            throw new InvalidOperationException(MotionDisabledMessage);
        }
    }

    private McpReturnValue ReportOutcome(MotionOutcome outcome, string acceptedMessage)
    {
        if (!outcome.Success)
        {
            throw new InvalidOperationException(outcome.Message);
        }

        return _motion.DryRun && !_motion.Enabled ? outcome.Message : acceptedMessage;
    }

    private string GetStatusJson()
    {
        var status = _motion.Status;
        SetState("enabled", status.Enabled);
        SetState("moving", status.Moving);
        SetState("last_error", status.LastError);

        return JsonSerializer.Serialize(new
        {
            enabled = status.Enabled,
            dry_run = status.DryRun,
            scope = "仅表示本语音助手服务的运动控制状态，不表示语音对话或机器人的整体状态。",
            moving = status.Moving,
            action_pending = status.ActionPending,
            ready = status.Ready,
            work_mode = status.WorkMode,
            speed = new { x = Math.Round(status.X, 2), y = Math.Round(status.Y, 2), z = Math.Round(status.Z, 2) },
            last_error = status.LastError
        });
    }

    /// <remarks>
    /// 工具参数从两个路径进来：JSON-RPC（值可能是 <see cref="JsonElement"/>）和进程内调用（原生类型）。
    /// <see cref="McpProperty.GetValue{T}"/> 只做 Convert.ChangeType，遇到 JsonElement 会退回默认值，
    /// 所以这里自己解。
    /// </remarks>
    private static string? ReadString(McpPropertyList properties, string name)
    {
        if (!properties.TryGetProperty(name, out var property) || property?.Value is null)
        {
            return null;
        }

        return property.Value switch
        {
            string text => text,
            JsonElement { ValueKind: JsonValueKind.String } element => element.GetString(),
            JsonElement element => element.ToString(),
            _ => property.Value.ToString(),
        };
    }

    private static int ReadInt(McpPropertyList properties, string name, int fallback)
    {
        if (!properties.TryGetProperty(name, out var property) || property?.Value is null)
        {
            return fallback;
        }

        switch (property.Value)
        {
            case int value:
                return value;
            case long value:
                return (int)value;
            case double value when double.IsFinite(value):
                return (int)Math.Round(value);
            case JsonElement { ValueKind: JsonValueKind.Number } element when element.TryGetInt32(out var number):
                return number;
            default:
                return int.TryParse(property.Value.ToString(), out var parsed) ? parsed : fallback;
        }
    }
}
