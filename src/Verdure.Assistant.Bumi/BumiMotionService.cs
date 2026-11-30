using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Noetix.Sdk.Bumi;

namespace Verdure.Assistant.Bumi;

/// <summary>
/// 运动控制：语音工具和手柄共用同一个 100 Hz 的 <c>PublishCmd</c> 发布循环。
/// </summary>
/// <remarks>
/// 官方语义（见 docs/motion-test.md）：
/// <list type="bullet">
/// <item><c>PublishCmd</c> 必须持续发布，停发就不动；空闲时发 <see cref="ControlCmd.Default"/>。</item>
/// <item>两次调用至少间隔 2 ms，所以频率上限取 200 Hz。</item>
/// <item>保护模式（workmode 26）优先级最高：姿态失稳时运控会自己失能，这里收到后立刻停发速度。</item>
/// </list>
/// 安全设计：默认关闭；速度/时长在代码里还有一层硬上限；每条指令都会自动停车，
/// 停车时补一段零速度脉冲，避免机器人保持最后一次速度。
/// </remarks>
public sealed class BumiMotionService : IAsyncDisposable
{
    private const double HardMaxLinear = 0.5;
    private const double HardMaxTurn = 0.6;
    private const double HardMaxDurationSeconds = 3.0;
    private const double HardMaxHoldSeconds = 30.0;
    private const int HardMaxPublishHz = 200;
    private const int MinPublishIntervalMs = 2;
    private const int StopBurstMs = 300;
    private const int ProtectionWorkMode = 26;
    private const int InitRetryMs = 30_000;

    private readonly BumiMediaSession _media;
    private readonly BumiMotionOptions _options;
    private readonly ILogger<BumiMotionService> _logger;
    private readonly object _gate = new();

    private Task<bool>? _initTask;
    private Task? _loopTask;
    private long _lastInitAttemptTicks;
    private long _stopAtTicks;
    private double _x;
    private double _y;
    private double _z;
    private volatile bool _moving;
    private bool _statusSubscribed;
    private bool _disposed;
    private string _lastError = string.Empty;
    private int _workMode = -1;

    public BumiMotionService(
        BumiMediaSession media,
        IOptions<BumiMotionOptions> options,
        ILogger<BumiMotionService> logger)
    {
        _media = media;
        _options = options.Value;
        _logger = logger;
    }

    public bool Enabled => _options.Enabled;

    public bool DryRun => _options.DryRun;

    public bool IsMoving => _moving;

    public MotionStatus Status
    {
        get
        {
            lock (_gate)
            {
                return new MotionStatus(
                    _options.Enabled,
                    _options.DryRun,
                    _moving,
                    _initTask is { IsCompletedSuccessfully: true } ready && ready.Result,
                    _lastError,
                    _workMode,
                    _x,
                    _y,
                    _z);
            }
        }
    }

    /// <summary>走一段时间，到点自动停。<paramref name="duration"/> 会被压进安全区间。</summary>
    public async Task<MotionOutcome> MoveAsync(double x, double y, double z, TimeSpan duration, CancellationToken cancellationToken = default)
    {
        if (!TryLimitVelocity(x, y, z, out var lx, out var ly, out var lz, out var error))
        {
            return MotionOutcome.Failed(error);
        }

        var capped = RobotMotionCommand.LimitDuration(duration, HardMaxDurationSeconds);

        // 模拟模式：只记录、只回话，不碰原生 SDK，也不初始化运控。
        if (!_options.Enabled)
        {
            RecordSimulated(lx, ly, lz, capped);
            return MotionOutcome.Ok(
                $"（模拟）已记录运动指令 x={lx:0.00} y={ly:0.00} z={lz:0.00}，{capped.TotalSeconds:0.0} 秒；没有向机器人发送任何指令。");
        }

        if (!await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false))
        {
            return MotionOutcome.Failed(_lastError);
        }

        lock (_gate)
        {
            if (_disposed)
            {
                return MotionOutcome.Failed("服务正在退出，没有执行运动指令。");
            }

            _x = lx;
            _y = ly;
            _z = lz;
            _stopAtTicks = Environment.TickCount64 + (long)capped.TotalMilliseconds;
            _moving = true;
            StartLoopLocked();
        }

        _logger.LogInformation("运动指令：x={X:0.00} y={Y:0.00} z={Z:0.00}，{Seconds:0.0} 秒", lx, ly, lz, capped.TotalSeconds);
        return MotionOutcome.Ok($"已执行运动指令，持续 {capped.TotalSeconds:0.0} 秒后自动停止。");
    }

    /// <summary>
    /// 手柄按住期间的持续运动：调用方每 100 ms 左右重来一次，松手时调用 <see cref="Stop"/>。
    /// </summary>
    public MotionOutcome Hold(double x, double y, double z)
    {
        if (!TryLimitVelocity(x, y, z, out var lx, out var ly, out var lz, out var error))
        {
            return MotionOutcome.Failed(error);
        }

        if (!_options.Enabled)
        {
            return MotionOutcome.Ok("（模拟）");
        }

        if (Status is not { Ready: true })
        {
            return MotionOutcome.Failed(_lastError.Length > 0 ? _lastError : "运动控制器未就绪。");
        }

        var holdMs = (int)Math.Clamp(_options.Gamepad.HoldMs, 100, 2000);
        lock (_gate)
        {
            if (_disposed)
            {
                return MotionOutcome.Failed("服务正在退出，没有执行运动指令。");
            }

            _x = lx;
            _y = ly;
            _z = lz;
            _stopAtTicks = Environment.TickCount64 + Math.Min(holdMs, (int)(HardMaxHoldSeconds * 1000));
            _moving = true;
            StartLoopLocked();
        }

        return MotionOutcome.Ok("ok");
    }

    /// <summary>立即停车（发零速度）。重复调用无副作用。</summary>
    public void Stop(string reason)
    {
        bool wasMoving;
        lock (_gate)
        {
            wasMoving = _moving;
            _moving = false;
            _x = 0;
            _y = 0;
            _z = 0;
            _stopAtTicks = Environment.TickCount64;
        }

        if (wasMoving)
        {
            _logger.LogInformation("运动停止：{Reason}", reason);
        }
    }

    private void StartLoopLocked()
    {
        if (_loopTask is { IsCompleted: false })
        {
            return;
        }

        _loopTask = Task.Run(PublishLoopAsync);
    }

    /// <summary>
    /// 持续发布速度，直到停车；停车后补一段零速度脉冲。若停车期间又来了新指令则继续。
    /// </summary>
    private async Task PublishLoopAsync()
    {
        var intervalMs = PublishIntervalMs;
        var high = HighController.Instance;
        try
        {
            while (true)
            {
                while (true)
                {
                    double x, y, z;
                    lock (_gate)
                    {
                        if (!_moving || Environment.TickCount64 >= _stopAtTicks)
                        {
                            break;
                        }

                        x = _x;
                        y = _y;
                        z = _z;
                    }

                    high.PublishCmd(x, y, z, ControlCmd.Default);
                    await Task.Delay(intervalMs).ConfigureAwait(false);
                }

                for (var elapsed = 0; elapsed < StopBurstMs; elapsed += intervalMs)
                {
                    high.PublishCmd(0, 0, 0, ControlCmd.Default);
                    await Task.Delay(intervalMs).ConfigureAwait(false);
                }

                lock (_gate)
                {
                    if (_moving && Environment.TickCount64 < _stopAtTicks)
                    {
                        continue;
                    }

                    _moving = false;
                    _x = 0;
                    _y = 0;
                    _z = 0;
                    return;
                }
            }
        }
        catch (Exception ex)
        {
            SetError($"发布运动指令失败：{ex.Message}");
            _logger.LogError(ex, "发布运动指令失败，已停车");
            lock (_gate)
            {
                _moving = false;
                _x = 0;
                _y = 0;
                _z = 0;
            }

            try
            {
                high.PublishCmd(0, 0, 0, ControlCmd.Default);
            }
            catch (Exception stopEx)
            {
                _logger.LogError(stopEx, "停车失败，请立刻用物理急停");
            }
        }
    }

    private int PublishIntervalMs =>
        Math.Max(MinPublishIntervalMs, (int)Math.Round(1000.0 / Math.Clamp(_options.PublishHz, 2, HardMaxPublishHz)));

    private bool TryLimitVelocity(
        double x, double y, double z, out double lx, out double ly, out double lz, out string error)
    {
        if (!_options.Enabled && !_options.DryRun)
        {
            lx = ly = lz = 0;
            error = "运动控制已禁用（BumiMotion:Enabled=false），没有执行任何动作。若只想验证语音链路，可打开 BumiMotion:DryRun。";
            return false;
        }

        var maxLinear = Math.Clamp(_options.MaxLinear, 0, HardMaxLinear);
        var maxTurn = Math.Clamp(_options.MaxTurn, 0, HardMaxTurn);
        if (!RobotMotionCommand.TryLimitVelocity(x, y, z, maxLinear, maxTurn, out lx, out ly, out lz))
        {
            error = "速度值无效（必须为有限数）。";
            return false;
        }

        error = string.Empty;
        return true;
    }

    private async Task<bool> EnsureInitializedAsync(CancellationToken cancellationToken)
    {
        Task<bool> init;
        lock (_gate)
        {
            if (_disposed)
            {
                _lastError = "服务正在退出，没有执行运动指令。";
                return false;
            }

            init = GetOrStartInitLocked();
        }

        if (!init.IsCompleted)
        {
            var timeout = TimeSpan.FromSeconds(Math.Clamp(_options.InitTimeoutSeconds, 3, 60));
            var finished = await Task.WhenAny(init, Task.Delay(timeout, cancellationToken)).ConfigureAwait(false);
            if (finished != init)
            {
                SetError($"运动控制器 {timeout.TotalSeconds:0} 秒内没有就绪（机器人未连接或运控未启动）。");
                return false;
            }
        }

        var ok = await init.ConfigureAwait(false);
        return ok && _lastError.Length == 0;
    }

    private Task<bool> GetOrStartInitLocked()
    {
        if (_initTask is { IsCompletedSuccessfully: true } success && success.Result)
        {
            return _initTask;
        }

        if (_initTask is { IsCompleted: true } &&
            Environment.TickCount64 - _lastInitAttemptTicks < InitRetryMs)
        {
            return _initTask;
        }

        _lastInitAttemptTicks = Environment.TickCount64;
        _initTask = Task.Run(InitializeNative);
        return _initTask;
    }

    private bool InitializeNative()
    {
        try
        {
            _media.ConfigureDds();
            var high = HighController.Instance;

            // 运控没就绪时这个调用会一直阻塞，所以它跑在线程池上，调用方只等有限时间。
            if (!high.Init())
            {
                SetError("HighController.Init() 返回 false：DDS 配置或运控状态不对。");
                return false;
            }

            try
            {
                high.SubscribeRobotHardwareStatus(OnHardwareStatus);
                _statusSubscribed = true;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "订阅机器人硬件状态失败，保护模式检测不可用");
            }

            lock (_gate)
            {
                _lastError = string.Empty;
            }

            _logger.LogInformation("运动控制器已就绪（PublishHz={Hz}）", Math.Clamp(_options.PublishHz, 2, HardMaxPublishHz));
            return true;
        }
        catch (Exception ex)
        {
            SetError($"运动控制器初始化失败：{ex.Message}");
            _logger.LogError(ex, "运动控制器初始化失败");
            return false;
        }
    }

    /// <summary>SDK 线程回调：只做判断和置位，不能阻塞。</summary>
    private void OnHardwareStatus(in RobotHardwareStatus status)
    {
        try
        {
            _workMode = status.WorkMode;
            if (status.WorkMode == ProtectionWorkMode && _moving)
            {
                Stop("运控进入保护模式（workmode 26）");
                _logger.LogWarning("运控进入保护模式，已停止发送速度指令；请检查机器人姿态与安全绳");
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "处理硬件状态失败");
        }
    }

    /// <summary>模拟模式：把指令记到状态里（不置 moving、不起 100 Hz 发布循环）。</summary>
    private void RecordSimulated(double x, double y, double z, TimeSpan duration)
    {
        lock (_gate)
        {
            _x = x;
            _y = y;
            _z = z;
            _lastError = string.Empty;
        }

        _logger.LogInformation(
            "（模拟）运动指令：x={X:0.00} y={Y:0.00} z={Z:0.00}，{Seconds:0.0} 秒（未发送给机器人）",
            x, y, z, duration.TotalSeconds);
    }

    private void SetError(string message)
    {
        lock (_gate)
        {
            _lastError = message;
        }
    }

    public async ValueTask DisposeAsync()
    {
        Task? loop;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _moving = false;
            _x = 0;
            _y = 0;
            _z = 0;
            _stopAtTicks = Environment.TickCount64;
            loop = _loopTask;
        }

        if (loop is not null)
        {
            // 等发布循环把零速度脉冲发完，别让机器人停在最后一个速度上。
            try
            {
                await loop.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "等待运动循环退出超时");
            }
        }

        if (_statusSubscribed)
        {
            try
            {
                HighController.Instance.SubscribeRobotHardwareStatus(null);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "取消订阅机器人硬件状态失败");
            }
        }
    }
}

/// <summary>运动服务对外暴露的状态，供 <c>GET /api/robot/status</c> 使用。</summary>
public readonly record struct MotionStatus(
    bool Enabled,
    bool DryRun,
    bool Moving,
    bool Ready,
    string LastError,
    int WorkMode,
    double X,
    double Y,
    double Z);
