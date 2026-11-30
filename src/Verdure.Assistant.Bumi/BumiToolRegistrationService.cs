using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Verdure.Assistant.Core.Interfaces;
using Verdure.Assistant.Core.Services.MCP;

namespace Verdure.Assistant.Bumi;

/// <summary>
/// 把机器人能力注册成 MCP 工具：拍照识图（<c>self.camera.*</c>）与运动（<c>self.robot.*</c>）。
/// </summary>
/// <remarks>
/// <see cref="McpServer"/> 注册进容器还不够，必须有人往里加工具；服务端建立会话后会发 <c>tools/list</c>，
/// 这里注册的工具就出现在列表里，大模型才能调用。
/// 注册放在后台服务里，避免初始化异常拖住整个进程启动。
/// </remarks>
internal sealed class BumiToolRegistrationService : BackgroundService
{
    private readonly McpServer _mcpServer;
    private readonly BumiMotionService _motion;
    private readonly IImageCaptureService? _capture;
    private readonly IVisionService? _vision;
    private readonly BumiCameraOptions _cameraOptions;
    private readonly ILoggerFactory _loggerFactory;
    private readonly ILogger<BumiToolRegistrationService> _logger;
    private readonly List<IDisposable> _devices = new();

    public BumiToolRegistrationService(
        McpServer mcpServer,
        BumiMotionService motion,
        IOptions<BumiCameraOptions> cameraOptions,
        ILoggerFactory loggerFactory,
        ILogger<BumiToolRegistrationService> logger,
        IImageCaptureService? capture = null,
        IVisionService? vision = null)
    {
        _mcpServer = mcpServer;
        _motion = motion;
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
            if (_cameraOptions.Enabled && _capture is not null)
            {
                var camera = new McpCameraDevice(
                    _mcpServer,
                    _loggerFactory.CreateLogger<McpCameraDevice>(),
                    _capture,
                    _vision);
                camera.SetExplainUrl(_cameraOptions.ExplainUrl, _cameraOptions.ExplainToken);
                _devices.Add(camera);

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

                if (string.IsNullOrWhiteSpace(_cameraOptions.ExplainUrl))
                {
                    _logger.LogWarning("未配置识图接口（BumiCamera:ExplainUrl），拍照可用但 take_photo 无法识图");
                }
                else if (string.IsNullOrWhiteSpace(_cameraOptions.ExplainToken))
                {
                    _logger.LogWarning(
                        "识图接口没有配置令牌（BumiCamera:ExplainToken），take_photo 的识图请求很可能被拒绝；" +
                        "令牌按官方文档在机器人上配置，不要提交进仓库");
                }

                _logger.LogInformation("已注册拍照识图工具 self.camera.*（识图接口 {Url}）", _cameraOptions.ExplainUrl);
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

            if (!_motion.Enabled)
            {
                _logger.LogWarning("运动工具已注册，但 BumiMotion:Enabled=false，调用只会返回“运动已禁用”");
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "注册机器人 MCP 工具失败，语音助手将只能对话");
        }

        return Task.CompletedTask;
    }

    public override Task StopAsync(CancellationToken cancellationToken)
    {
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
