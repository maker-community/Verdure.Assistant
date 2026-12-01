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
    private const int DisabledWorkMode = 30;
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

    /// <summary>待下发/已排期的动作。官方语义：动作要在连续的 Default 流里发一次。</summary>
    private readonly Queue<ScheduledAction> _actions = new();

    /// <summary>发布流要保持到什么时候（停车余量、动作执行窗口都靠它）。</summary>
    private long _streamUntilTicks;

    /// <summary>动作窗口结束时间，只用于状态展示。</summary>
    private long _actionUntilTicks;

    private bool _statusSubscribed;
    private bool _disposed;
    private string _lastError = string.Empty;
    private int _workMode = -1;

    // 驱动诊断：关节位置快照，用来判断运控有没有真的在动
    private readonly double[] _motorPos = new double[RobotHardwareStatus.MotorCount];
    private readonly double[] _motorBaseline = new double[RobotHardwareStatus.MotorCount];
    private readonly object _diagGate = new();
    private long _lastDiagTicks;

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

    /// <summary>预热：打开运动时在后台把运控初始化好，别等第一次指令才初始化（那会让头几秒的手柄输入全部落空）。</summary>
    public Task<bool> WarmUpAsync(CancellationToken cancellationToken = default) =>
        EnsureInitializedAsync(cancellationToken);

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
                    _actions.Count > 0 || Environment.TickCount64 < _actionUntilTicks,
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
            if (!_moving)
            {
                CaptureMotorBaseline();
                PrimeWalkLocked();
            }

            _moving = true;
            StartLoopLocked();

            _logger.LogInformation("运动指令：x={X:0.00} y={Y:0.00} z={Z:0.00}，{Seconds:0.0} 秒", lx, ly, lz, capped.TotalSeconds);
        }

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
            // 还没初始化过（刚启动就推摇杆）：后台补一次，下一次采样就能动。
            if (_options.Enabled && _initTask is null or { IsCompleted: true })
            {
                _ = Task.Run(() => EnsureInitializedAsync(CancellationToken.None), CancellationToken.None);
            }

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
            if (!_moving)
            {
                CaptureMotorBaseline();
                PrimeWalkLocked();
            }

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

    /// <summary>
    /// 停车并让机器人**站定**：清掉速度与排队中的动作，然后继续发一段零速度的 Default。
    /// </summary>
    /// <remarks>
    /// 用于手柄断联/数据超时这类必须"立刻收住"的场合。零速 Default 能让走路步态收住、原地站住；
    /// 刻意不发 <see cref="ControlCmd.Start"/> —— 那在 workmode≠30 时是"使能开关"，会把机器人当场失能。
    /// </remarks>
    public void StopAndSettle(string reason)
    {
        bool publish;
        lock (_gate)
        {
            _actions.Clear();
            _actionUntilTicks = 0;
            _moving = false;
            _x = 0;
            _y = 0;
            _z = 0;
            _stopAtTicks = Environment.TickCount64;

            var settleMs = Math.Clamp(_options.SettleMs, 0, 5000);
            _streamUntilTicks = Math.Max(_streamUntilTicks, Environment.TickCount64 + settleMs);

            publish = settleMs > 0 && IsReadyLocked();
            if (publish)
            {
                StartLoopLocked();
            }
        }

        _logger.LogWarning("停车并站定（{Ms} ms 零速）：{Reason}", _options.SettleMs, reason);
    }

    /// <summary>
    /// 触发一个出厂预设动作（挥手/欢呼/握手/擦眼泪）。
    /// </summary>
    /// <remarks>
    /// 官方语义：动作要在**连续的 Default 流里发一次**，然后继续发 Default 直到动作自己结束并回到走路模式。
    /// 这里先停车、再排期，按实测的时间线发（预流 → 动作一次 → 继续 Default）。
    /// </remarks>
    public async Task<MotionOutcome> PerformActionAsync(ControlCmd action, CancellationToken cancellationToken = default)
    {
        if (!RobotActionCatalog.IsAllowed(action))
        {
            return MotionOutcome.Failed($"动作 {action} 不是可触发的预设动作。可用：{RobotActionCatalog.Names}。");
        }

        if (!_options.Enabled && !_options.DryRun)
        {
            return MotionOutcome.Failed(
                "运动控制已禁用（BumiMotion:Enabled=false），没有执行任何动作。若只想验证语音链路，可打开 BumiMotion:DryRun。");
        }

        if (_options.DryRun && !_options.Enabled)
        {
            RecordSimulatedAction(action);
            return MotionOutcome.Ok($"（模拟）已记录动作 {RobotActionCatalog.ToName(action)}；没有向机器人发送任何指令。");
        }

        if (!await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false))
        {
            return MotionOutcome.Failed(_lastError);
        }

        int workMode;
        lock (_gate)
        {
            workMode = _workMode;
        }

        if (workMode is ProtectionWorkMode or DisabledWorkMode)
        {
            return MotionOutcome.Failed(
                $"当前 workmode={workMode}（{(workMode == ProtectionWorkMode ? "保护模式" : "失能模式")}），机器人会忽略动作指令。" +
                "请先确认姿态与安全绳，并在确认安全后再让人工恢复，不要靠软件强行唤醒。");
        }

        var now = Environment.TickCount64;
        var preDelay = Math.Clamp(_options.ActionPreDelayMs, 0, 3000);
        var window = Math.Clamp(_options.ActionLockoutMs, 1000, 15000);
        lock (_gate)
        {
            if (_disposed)
            {
                return MotionOutcome.Failed("服务正在退出，没有执行动作。");
            }

            // 动作期间不要再发速度，避免和预设动作抢控制权。
            _moving = false;
            _x = 0;
            _y = 0;
            _z = 0;

            _actions.Enqueue(new ScheduledAction(now + preDelay, action));
            _actionUntilTicks = now + preDelay + Math.Max(window, RobotActionCatalog.DefaultStreamMs(action));
            _streamUntilTicks = Math.Max(_streamUntilTicks, _actionUntilTicks);
            StartLoopLocked();
        }

        var name = RobotActionCatalog.ToName(action);
        _logger.LogInformation("动作已排期：{Action}（{Delay} ms 后下发，workmode 当前 {Mode}）", name, preDelay, workMode);
        return MotionOutcome.Ok($"已让机器人{Describe(name)}，动作执行完会自动回到走路模式。");
    }

    private static string Describe(string name) => name switch
    {
        "swing" => "挥手打招呼",
        "cheer" => "欢呼",
        "shake" => "握手",
        "tear" => "擦眼泪",
        _ => name,
    };

    private bool IsReadyLocked() => _initTask is { IsCompletedSuccessfully: true } ready && ready.Result;

    /// <summary>开始驱动时是否要先补一次 <see cref="ControlCmd.Walk"/>（官方 LB+X 的做法）。</summary>
    private bool ShouldPrimeWalk =>
        string.Equals(_options.DriveAction, "walk", StringComparison.OrdinalIgnoreCase);

    /// <summary>已经补过 Walk，不用每次驱动都重发。</summary>
    private bool _walkPrimed;

    /// <summary>开始驱动时补一次 Walk：官方示例里它是"进入走路"的开关，光发速度不迈步。</summary>
    private void PrimeWalkLocked()
    {
        if (!ShouldPrimeWalk || _walkPrimed)
        {
            return;
        }

        _walkPrimed = true;
        _actions.Enqueue(new ScheduledAction(Environment.TickCount64, ControlCmd.Walk));
        _streamUntilTicks = Math.Max(_streamUntilTicks, Environment.TickCount64 + 1000);
        _logger.LogInformation("开始驱动：先补一次 ControlCmd.Walk（官方 LB+X 语义）");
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
    /// 持续发布：速度 → 零速余量 → 动作 → Default。全部窗口结束、且没有新指令时才退出。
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
                    ControlCmd? dueAction = null;
                    double x = 0, y = 0, z = 0;
                    bool active;
                    bool activeVelocity = false;

                    lock (_gate)
                    {
                        var now = Environment.TickCount64;
                        if (_actions.Count > 0 && _actions.Peek().AtTicks <= now)
                        {
                            dueAction = _actions.Dequeue().Action;
                            active = true;
                        }
                        else
                        {
                            var moving = _moving && now < _stopAtTicks;
                            active = moving || now < _streamUntilTicks || _actions.Count > 0;
                            if (moving)
                            {
                                x = _x;
                                y = _y;
                                z = _z;
                                activeVelocity = true;
                            }
                            else
                            {
                                _moving = false;
                                _x = 0;
                                _y = 0;
                                _z = 0;
                            }
                        }

                        if (!active)
                        {
                            _moving = false;
                            _x = 0;
                            _y = 0;
                            _z = 0;
                        }
                    }

                    if (!active)
                    {
                        break;
                    }

                    high.PublishCmd(x, y, z, dueAction ?? ControlCmd.Default);
                    if (dueAction is { } sent)
                    {
                        _logger.LogInformation(
                            "动作已下发：{Action}（workmode {Mode}）", RobotActionCatalog.ToName(sent), _workMode);
                    }
                    else if (x != 0 || y != 0 || z != 0)
                    {
                        LogDriveDiagnostics();
                    }

                    await Task.Delay(intervalMs).ConfigureAwait(false);
                }

                for (var elapsed = 0; elapsed < StopBurstMs; elapsed += intervalMs)
                {
                    high.PublishCmd(0, 0, 0, ControlCmd.Default);
                    await Task.Delay(intervalMs).ConfigureAwait(false);
                }

                lock (_gate)
                {
                    if (_moving || _actions.Count > 0 || Environment.TickCount64 < _streamUntilTicks)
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

            // 记录关节位置，驱动期间用它判断"运控到底有没有在动腿"。
            for (var i = 0; i < RobotHardwareStatus.MotorCount; i++)
            {
                _motorPos[i] = status.MotorData[i].Pos;
            }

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

    /// <summary>
    /// 驱动期间周期性记录关节位移，用来区分"指令没发出去"和"运控收到了但不迈步"。
    /// </summary>
    private void LogDriveDiagnostics()
    {
        var now = Environment.TickCount64;
        if (now - _lastDiagTicks < 500)
        {
            return;
        }

        _lastDiagTicks = now;

        double maxDelta = 0;
        double maxAbs = 0;
        lock (_diagGate)
        {
            for (var i = 0; i < _motorPos.Length; i++)
            {
                var delta = Math.Abs(_motorPos[i] - _motorBaseline[i]);
                if (delta > maxDelta)
                {
                    maxDelta = delta;
                }

                if (Math.Abs(_motorPos[i]) > maxAbs)
                {
                    maxAbs = Math.Abs(_motorPos[i]);
                }
            }
        }

        _logger.LogInformation(
            "驱动诊断：workmode={Mode} 指令 x={X:0.00} y={Y:0.00} z={Z:0.00}，关节最大位移 {Delta:0.000} rad（相对开始驱动时）",
            _workMode, _x, _y, _z, maxDelta);
    }

    private void CaptureMotorBaseline()
    {
        lock (_diagGate)
        {
            Array.Copy(_motorPos, _motorBaseline, _motorPos.Length);
        }

        _lastDiagTicks = 0;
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

    private void RecordSimulatedAction(ControlCmd action)
    {
        _logger.LogInformation(
            "（模拟）动作：{Action}（未发送给机器人）", RobotActionCatalog.ToName(action));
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
    bool ActionPending,
    bool Ready,
    string LastError,
    int WorkMode,
    double X,
    double Y,
    double Z);

/// <summary>排期中的动作：到点后在发布流里发一次。</summary>
internal readonly record struct ScheduledAction(long AtTicks, Noetix.Sdk.Bumi.ControlCmd Action);
