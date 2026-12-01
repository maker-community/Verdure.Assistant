using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Verdure.Assistant.Core.Events;
using Verdure.Assistant.Core.Interfaces;
using Verdure.Assistant.Core.Services.MCP;

namespace Verdure.Assistant.Bumi;

/// <summary>
/// 把机器人能力注册成 MCP 工具：拍照识图（<c>self.camera.*</c>）与运动（<c>self.robot.*</c>）。
/// </summary>
/// <remarks>
/// <see cref="McpServer"/> 注册进容器还不够，必须有人往里加工具；服务端建立会话后会发 <c>tools/list</c>，
/// 这里注册的工具就出现在列表里，大模型才能调用。
/// 识图接口不写死：服务端在 MCP <c>initialize</c> 里下发 <c>capabilities.vision</c>（URL + 会话令牌），
/// 这里收到后转给 <see cref="McpCameraDevice"/>。
/// 注册放在后台服务里，避免初始化异常拖住整个进程启动。
/// </remarks>
internal sealed class BumiToolRegistrationService : BackgroundService
{
    private readonly McpServer _mcpServer;
    private readonly BumiMotionService _motion;
    private readonly IVoiceChatService _voiceChat;
    private readonly IImageCaptureService? _capture;
    private readonly IVisionService? _vision;
    private readonly BumiCameraOptions _cameraOptions;
    private readonly ILoggerFactory _loggerFactory;
    private readonly ILogger<BumiToolRegistrationService> _logger;
    private readonly List<IDisposable> _devices = new();

    private McpCameraDevice? _camera;
    private VisionCapabilityEventArgs? _pendingVision;

    public BumiToolRegistrationService(
        McpServer mcpServer,
        BumiMotionService motion,
        IVoiceChatService voiceChat,
        IOptions<BumiCameraOptions> cameraOptions,
        ILoggerFactory loggerFactory,
        ILogger<BumiToolRegistrationService> logger,
        IImageCaptureService? capture = null,
        IVisionService? vision = null)
    {
        _mcpServer = mcpServer;
        _motion = motion;
        _voiceChat = voiceChat;
        _cameraOptions = cameraOptions.Value;
        _loggerFactory = loggerFactory;
        _logger = logger;
        _capture = capture;
        _vision = vision;
    }

    protected override Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            _voiceChat.VisionCapabilityReceived += OnVisionCapability;

            if (_cameraOptions.Enabled && _capture is not null)
            {
                var camera = new McpCameraDevice(
                    _mcpServer,
                    _loggerFactory.CreateLogger<McpCameraDevice>(),
                    _capture,
                    _vision);
                camera.SetExplainUrl(_cameraOptions.ExplainUrl, _cameraOptions.ExplainToken);
                _camera = camera;
                _devices.Add(camera);

                if (_pendingVision is not null)
                {
                    camera.SetExplainUrl(_pendingVision.Url, _pendingVision.Token ?? string.Empty);
                }

                // 基类在构造期间就注册工具，那时 Name 还是空的，留下一个 self..get_device_status；
                // 机器人也没有可截的屏幕，分辨率也是硬件固定的，这两个工具一并去掉，
                // 免得模型调用必然失败或什么都不做的工具。
                _mcpServer.RemoveTool("self..get_device_status");
                _mcpServer.RemoveTool("self.screen.take_screenshot");
                _mcpServer.RemoveTool("self.camera.set_resolution");
                _mcpServer.AddTool(
                    "self.camera.get_device_status",
                    "获取摄像头状态：是否可用、已拍张数、最近一次拍照时间。",
                    new McpPropertyList(),
                    _ => Task.FromResult(new McpReturnValue { Value = camera.GetDeviceStatusJson() }));

                _logger.LogInformation("已注册拍照识图工具 self.camera.*（识图接口等服务器下发）");
            }

            var robot = new RobotMotionMcpDevice(
                _mcpServer,
                _motion,
                _loggerFactory.CreateLogger<RobotMotionMcpDevice>());
            _devices.Add(robot);

            _logger.LogInformation(
                "MCP 工具注册完成，共 {Count} 个：{Tools}",
                _mcpServer.GetTools().Count,
                string.Join(", ", _mcpServer.GetTools().Select(tool => tool.Name)));

            if (!_motion.Enabled && !_motion.DryRun)
            {
                _logger.LogInformation("本服务未启用真实运动控制；移动和预设动作工具会拒绝请求，语音对话不受影响");
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "注册机器人 MCP 工具失败，语音助手将只能对话");
        }

        return Task.CompletedTask;
    }

    /// <summary>连接建立后服务端会下发识图接口；拿到的 URL/令牌优先于配置里的默认值。</summary>
    private void OnVisionCapability(object? sender, VisionCapabilityEventArgs e)
    {
        _pendingVision = e;
        var camera = _camera;
        if (camera is null)
        {
            return;
        }

        camera.SetExplainUrl(e.Url, e.Token ?? string.Empty);
        _logger.LogInformation("拍照识图接口已切换为服务端下发的地址：{Url}", e.Url);
    }

    public override Task StopAsync(CancellationToken cancellationToken)
    {
        _voiceChat.VisionCapabilityReceived -= OnVisionCapability;

        foreach (var device in _devices)
        {
            try
            {
                device.Dispose();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "释放 MCP 设备失败");
            }
        }

        _devices.Clear();
        return base.StopAsync(cancellationToken);
    }
}
