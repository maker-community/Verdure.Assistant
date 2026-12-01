using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Verdure.Assistant.Bumi;
using Verdure.Assistant.Core.Services.MCP;
using Xunit;

namespace Verdure.Assistant.Bumi.Tests;

public class RobotMotionMcpDeviceTests
{
    private static (McpServer Server, RobotMotionMcpDevice Device) Create(bool enabled, bool dryRun = false)
    {
        var media = new BumiMediaSession(
            Options.Create(new BumiAudioOptions { DdsConfigPath = "config/dds.xml" }),
            NullLogger<BumiMediaSession>.Instance);
        var motion = new BumiMotionService(
            media,
            Options.Create(new BumiMotionOptions { Enabled = enabled, DryRun = dryRun }),
            NullLogger<BumiMotionService>.Instance);
        var server = new McpServer(NullLogger<McpServer>.Instance);
        var device = new RobotMotionMcpDevice(server, motion, NullLogger<RobotMotionMcpDevice>.Instance);
        return (server, device);
    }

    private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement.Clone();

    [Fact]
    public void Registers_its_tools_under_the_robot_prefix()
    {
        var (server, _) = Create(enabled: false);
        var names = server.GetTools().Select(tool => tool.Name).ToList();

        Assert.Contains("self.robot.walk", names);
        Assert.Contains("self.robot.stop", names);
        Assert.Contains("self.robot.get_device_status", names);
    }

    [Theory]
    [InlineData("self.robot.walk", "direction", "forward")]
    [InlineData("self.robot.action", "action", "swing")]
    public async Task Disabled_motion_reports_a_tool_error_scoped_to_this_service(string tool, string parameter, string value)
    {
        var (server, _) = Create(enabled: false);

        var result = await server.CallToolAsync(tool, new Dictionary<string, object>
        {
            [parameter] = value,
        });

        using var document = JsonDocument.Parse(result);
        var reply = document.RootElement;
        Assert.True(reply.GetProperty("isError").GetBoolean());
        var text = reply.GetProperty("content")[0].GetProperty("text").GetString();
        Assert.Contains("本语音助手服务未启用真实运动控制", text);
        Assert.Contains("本次未向机器人发送运动指令", text);
        Assert.Contains("不影响语音对话", text);
    }

    [Theory]
    [InlineData("self.robot.walk", "direction", "forward")]
    [InlineData("self.robot.action", "action", "swing")]
    public async Task Dry_run_reports_simulation_instead_of_physical_execution(string tool, string parameter, string value)
    {
        var (server, _) = Create(enabled: false, dryRun: true);

        var result = await server.CallToolAsync(tool, new Dictionary<string, object> { [parameter] = value });

        using var document = JsonDocument.Parse(result);
        var reply = document.RootElement;
        Assert.False(reply.GetProperty("isError").GetBoolean());
        var text = reply.GetProperty("content")[0].GetProperty("text").GetString();
        Assert.Contains("模拟", text);
        Assert.Contains("没有向机器人发送任何指令", text);
    }

    [Fact]
    public async Task Walk_reports_an_unknown_direction_instead_of_moving()
    {
        var (server, _) = Create(enabled: false);

        var result = await server.CallToolAsync("self.robot.walk", new Dictionary<string, object>
        {
            ["direction"] = Json("\"sideways\""),
        });

        Assert.Contains("不认识的方向", result);
    }

    [Fact]
    public async Task Stop_is_accepted_even_when_motion_is_disabled()
    {
        var (server, _) = Create(enabled: false);

        var result = await server.CallToolAsync("self.robot.stop", new Dictionary<string, object>());

        Assert.Contains("已停止", result);
    }

    [Fact]
    public async Task Status_reports_motion_as_disabled()
    {
        var (server, _) = Create(enabled: false);

        var result = await server.CallToolAsync("self.robot.get_device_status", new Dictionary<string, object>());

        Assert.Contains("enabled", result);
        Assert.Contains("moving", result);
        Assert.Contains("false", result);
    }
}
