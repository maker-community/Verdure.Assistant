using Microsoft.Extensions.Logging.Abstractions;
using Verdure.Assistant.Core.Services.MCP;
using Xunit;

namespace Verdure.Assistant.Bumi.Tests;

/// <summary>
/// 工具参数从 JSON-RPC 进来时是 JsonElement（早期实现甚至是带引号的 GetRawText），
/// 必须归一化成 CLR 值，否则 "forward" 会变成 "\"forward\""，方向/枚举参数全部解析失败。
/// </summary>
public class McpToolArgumentTests
{
    private static (McpServer Server, List<string> Seen) Create()
    {
        var seen = new List<string>();
        var server = new McpServer(NullLogger<McpServer>.Instance);
        server.AddTool(
            "self.robot.walk",
            "走",
            new McpPropertyList
            {
                new("direction", McpPropertyType.String, "方向"),
                new("seconds", 1, 1, 3, "时长"),
            },
            props =>
            {
                seen.Add(props["direction"].GetValue<string>() ?? "<null>");
                seen.Add(props["seconds"].GetValue<int>().ToString());
                return Task.FromResult<McpReturnValue>("ok");
            });

        return (server, seen);
    }

    [Fact]
    public async Task Json_rpc_arguments_arrive_without_json_quotes()
    {
        var (server, seen) = Create();
        var request = """
            {"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"self.robot.walk","arguments":{"direction":"forward","seconds":2}}}
            """;

        await server.HandleRequestAsync(request);

        Assert.Equal(new[] { "forward", "2" }, seen);
    }

    [Fact]
    public async Task Typed_arguments_are_normalized_too()
    {
        var (server, seen) = Create();

        await server.CallToolAsync("self.robot.walk", new Dictionary<string, object>
        {
            ["direction"] = System.Text.Json.JsonDocument.Parse("\"turn_left\"").RootElement.Clone(),
            ["seconds"] = System.Text.Json.JsonDocument.Parse("3").RootElement.Clone(),
        });

        Assert.Equal(new[] { "turn_left", "3" }, seen);
    }
}
