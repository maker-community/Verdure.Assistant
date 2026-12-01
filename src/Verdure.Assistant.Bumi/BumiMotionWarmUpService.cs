using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Verdure.Assistant.Bumi;

/// <summary>
/// 打开运动时在后台预热运控（<c>HighController.Init</c> + 状态订阅）。
/// </summary>
/// <remarks>
/// 之前是"第一次指令才初始化"，结果是：服务刚起来就推手柄 → 每次都被"运动控制器未就绪"挡掉，
/// 用户以为手柄坏了（实测踩过）。运控没就绪时 <c>Init()</c> 会一直阻塞，所以放在后台线程，不拖住启动。
/// </remarks>
internal sealed class BumiMotionWarmUpService : BackgroundService
{
    private readonly BumiMotionService _motion;
    private readonly BumiMotionOptions _options;
    private readonly ILogger<BumiMotionWarmUpService> _logger;

    public BumiMotionWarmUpService(
        BumiMotionService motion,
        Microsoft.Extensions.Options.IOptions<BumiMotionOptions> options,
        ILogger<BumiMotionWarmUpService> logger)
    {
        _motion = motion;
        _options = options.Value;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_options.Enabled || _options.DryRun)
        {
            return;
        }

        _logger.LogInformation("正在后台初始化运控（首次会阻塞一会儿，取决于 DDS 是否可达）");
        var ready = await _motion.WarmUpAsync(stoppingToken).ConfigureAwait(false);

        if (stoppingToken.IsCancellationRequested)
        {
            return;
        }

        if (ready)
        {
            var status = _motion.Status;
            _logger.LogInformation("运控已就绪：workmode={WorkMode}。手柄与语音指令现在可以正常下发", status.WorkMode);
        }
        else
        {
            _logger.LogWarning(
                "运控初始化失败：{Error}。手柄输入仍会被记录，但运动指令会一直返回未就绪",
                _motion.Status.LastError);
        }
    }
}
