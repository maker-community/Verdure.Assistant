using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Verdure.Assistant.Core.Services.MCP;
using Xunit;

namespace Verdure.Assistant.Bumi.Tests;

public class McpToolsCallResponseTests
{
    [Fact]
    public async Task Tools_call_reply_echoes_the_request_id_and_returns_text_content()
    {
        var server = new McpServer(NullLogger<McpServer>.Instance);
        server.AddTool(
            "self.camera.take_photo",
            "拍照识图",
            new McpPropertyList { new("question", McpPropertyType.String, "问题") },
            props => Task.FromResult(new McpReturnValue { Value = $"照片分析结果：{props["question"].GetValue<string>()}" }));

        var request = """
            {"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"self.camera.take_photo","arguments":{"question":"这是什么"}}}
            """;

        var responseJson = await server.HandleRequestAsync(request);

        using var document = JsonDocument.Parse(responseJson);
        var root = document.RootElement;
        Assert.Equal("2.0", root.GetProperty("jsonrpc").GetString());
        Assert.Equal(4, root.GetProperty("id").GetInt32());

        var result = root.GetProperty("result");
        var content = result.GetProperty("content")[0];
        Assert.Equal("text", content.GetProperty("type").GetString());
        Assert.Contains("照片分析结果", content.GetProperty("text").GetString());
        Assert.False(result.GetProperty("isError").GetBoolean());
    }

    [Fact]
    public void Tools_list_reply_omits_next_cursor_so_the_server_stops_paging()
    {
        var json = Verdure.Assistant.Core.Services.WebSocketProtocol.CreateMcpToolsListResponseMessage(
            "session",
            7,
            new List<SimpleMcpTool> { new() { Name = "self.robot.walk", Description = "走" } },
            null);

        using var document = JsonDocument.Parse(json);
        var result = document.RootElement.GetProperty("payload").GetProperty("result");
        Assert.Equal(7, document.RootElement.GetProperty("payload").GetProperty("id").GetInt32());
        Assert.Equal(1, result.GetProperty("tools").GetArrayLength());
        Assert.False(result.TryGetProperty("nextCursor", out _));
    }
}
