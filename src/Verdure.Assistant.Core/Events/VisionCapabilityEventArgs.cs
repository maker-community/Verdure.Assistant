namespace Verdure.Assistant.Core.Events;

/// <summary>
/// 服务端在 MCP <c>initialize</c> 的 <c>capabilities.vision</c> 里下发的识图接口。
/// </summary>
/// <remarks>
/// 实测（2026-11-30，api.tenclass.net）：服务端会给出 <c>url</c> 与会话级 <c>token</c>，
/// 设备用它把照片交回去识图。URL 与会话绑定，所以每次连接都要重新取。
/// </remarks>
public sealed class VisionCapabilityEventArgs : EventArgs
{
    public VisionCapabilityEventArgs(string url, string? token)
    {
        Url = url;
        Token = token;
    }

    /// <summary>识图接口地址（multipart：question + file）。</summary>
    public string Url { get; }

    /// <summary>会话级 Bearer 令牌；可能为空。</summary>
    public string? Token { get; }
}
