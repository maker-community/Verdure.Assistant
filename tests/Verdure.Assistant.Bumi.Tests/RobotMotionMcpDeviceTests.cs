using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Verdure.Assistant.Bumi;
using Verdure.Assistant.Core.Services.MCP;
using Xunit;

namespace Verdure.Assistant.Bumi.Tests;

public class RobotMotionMcpDeviceTests
{
    private static (McpServer Server, RobotMotionMcpDevice Device) Create(bool enabled)
    {
        var media = new BumiMediaSession(
            Options.Create(new BumiAudioOptions { DdsConfigPath = "config/dds.xml" }),
            NullLogger<BumiMediaSession>.Instance);
        var motion = new BumiMotionService(
            media,
            Options.Create(new BumiMotionOptions { Enabled = enabled }),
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

    [Fact]
    public async Task Walk_refuses_to_move_when_motion_is_disabled()
    {
        var (server, _) = Create(enabled: false);

        var result = await server.CallToolAsync("self.robot.walk", new Dictionary<string, object>
        {
            ["direction"] = Json("\"forward\""),
            ["seconds"] = Json("2"),
            ["speed_percent"] = Json("50"),
        });

        Assert.Contains("禁用", result);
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
