using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Verdure.Assistant.Bumi;

/// <summary>Linux 手柄事件（<c>/dev/input/js*</c>，见 <c>linux/joystick.h</c>）。</summary>
internal readonly record struct JoystickEvent(uint Time, short Value, byte Type, byte Number)
{
    public const byte ButtonType = 0x01;
    public const byte AxisType = 0x02;
    public const byte InitFlag = 0x80;

    public bool IsButton => (Type & ~InitFlag) == ButtonType;

    public bool IsAxis => (Type & ~InitFlag) == AxisType;
}

/// <summary>只读的 Linux joystick 设备封装，用于打开 <c>/dev/input/js0</c> 并逐条读事件。</summary>
internal sealed class LinuxJoystick : IDisposable
{
    public const int EventSize = 8;

    private readonly FileStream _stream;

    private LinuxJoystick(FileStream stream) => _stream = stream;

    public static bool TryOpen(string path, out LinuxJoystick? joystick, out string error)
    {
        joystick = null;
        try
        {
            // 字符设备不能用异步读；阻塞读留在线程池线程上，Dispose 关掉流即可让它返回。
            var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, bufferSize: 0);
            joystick = new LinuxJoystick(stream);
            error = string.Empty;
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>阻塞读一条事件；设备关闭或出错时返回 false。</summary>
    public bool TryReadEvent(out JoystickEvent evt)
    {
        Span<byte> buffer = stackalloc byte[EventSize];
        var read = _stream.Read(buffer);
        if (read < EventSize)
        {
            evt = default;
            return false;
        }

        evt = new JoystickEvent(
            BitConverter.ToUInt32(buffer[..4]),
            BitConverter.ToInt16(buffer[4..6]),
            buffer[6],
            buffer[7]);
        return true;
    }

    public void Dispose() => _stream.Dispose();
}

/// <summary>手柄当前状态；16 个按键、8 个轴足够覆盖 Xbox 手柄。</summary>
internal sealed class JoystickState
{
    private const int AxisCount = 8;
    private const int ButtonCount = 16;

    private readonly object _gate = new();
    private readonly short[] _axes = new short[AxisCount];
    private readonly bool[] _buttons = new bool[ButtonCount];
    private long _lastEventTicks = Environment.TickCount64;

    public long LastEventTicks
    {
        get
        {
            lock (_gate)
            {
                return _lastEventTicks;
            }
        }
    }

    public void Apply(in JoystickEvent evt)
    {
        lock (_gate)
        {
            _lastEventTicks = Environment.TickCount64;
            if (evt.IsAxis && evt.Number < AxisCount)
            {
                _axes[evt.Number] = evt.Value;
            }
            else if (evt.IsButton && evt.Number < ButtonCount)
            {
                _buttons[evt.Number] = evt.Value != 0;
            }
        }
    }

    public GamepadCommand Map(BumiGamepadOptions options)
    {
        lock (_gate)
        {
            return GamepadMapper.Map(_axes, _buttons, options);
        }
    }

    /// <summary>复制一份当前状态，供日志/状态接口使用。</summary>
    public (short[] Axes, bool[] Buttons) Snapshot()
    {
        lock (_gate)
        {
            return ((short[])_axes.Clone(), (bool[])_buttons.Clone());
        }
    }

    public bool DeadmanPressed(BumiGamepadOptions options)
    {
        lock (_gate)
        {
            return options.DeadmanButton >= 0 &&
                options.DeadmanButton < ButtonCount &&
                _buttons[options.DeadmanButton];
        }
    }
}


/// <summary>
/// 读手柄事件并驱动运动服务：按住 deadman 键才动，松开、掉线或数据超时立刻停。
/// </summary>
/// <remarks>
/// 三种模式：
/// <list type="bullet">
/// <item><c>Gamepad:MonitorOnly=true</c> 或运动总开关关闭：只读、只打日志、只更新状态接口，永远不发运动指令。</item>
/// <item><c>BumiMotion:DryRun=true</c>：模拟模式，日志里能看出大模型/手柄想发什么，但不碰 SDK。</item>
/// <item>否则正常驱动，deadman 松开立即停。</item>
/// </list>
/// 摇杆/按键的原始数据对不上时，先看日志里打印的轴号，再改 <see cref="BumiGamepadOptions"/> 的轴映射。
/// </remarks>
public sealed class GamepadTeleopService : BackgroundService
{
    private const int TickMs = 100;
    private const int StaleMs = 1000;
    private const int ReconnectDelayMs = 5000;
    private const int AxisLogIntervalMs = 250;
    private const int AxisLogThreshold = 1500;

    private static readonly string[] AxisNames = { "LX", "LY", "LT", "RX", "RY", "RT", "DX", "DY" };

    private static readonly string[] ButtonNames =
    {
        "A", "B", "X", "Y", "LB", "RB", "Back", "Start", "Guide", "LS", "RS", "11", "12", "13", "14", "15"
    };

    private readonly BumiMotionService _motion;
    private readonly BumiGamepadOptions _gamepad;
    private readonly ILogger<GamepadTeleopService> _logger;
    private readonly object _gate = new();

    private readonly short[] _loggedAxes = new short[8];
    private readonly bool[] _loggedButtons = new bool[16];
    private GamepadSnapshot _snapshot = GamepadSnapshot.Off;
    private long _lastAxisLogTicks;
    private bool _holdFailureLogged;

    public GamepadTeleopService(
        BumiMotionService motion,
        IOptions<BumiMotionOptions> options,
        ILogger<GamepadTeleopService> logger)
    {
        _motion = motion;
        _gamepad = options.Value.Gamepad;
        _logger = logger;
    }

    /// <summary>给 <c>GET /api/robot/gamepad</c> 用的实时状态。</summary>
    public GamepadSnapshot Snapshot
    {
        get
        {
            lock (_gate)
            {
                return _snapshot;
            }
        }
    }

    /// <summary>只有明确打开运动且没设成只监听时才真的发指令。</summary>
    private bool CanDrive => _motion.Enabled && !_gamepad.MonitorOnly;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_gamepad.Enabled)
        {
            _logger.LogInformation("手柄未启用（BumiMotion:Gamepad:Enabled=false）");
            UpdateSnapshot(GamepadSnapshot.Off with { DevicePath = _gamepad.DevicePath, MonitorOnly = _gamepad.MonitorOnly });
            return;
        }

        if (!OperatingSystem.IsLinux())
        {
            _logger.LogWarning("手柄只能在机器人（Linux）上读取，当前平台已跳过");
            UpdateSnapshot(GamepadSnapshot.Off with
            {
                Enabled = true,
                DevicePath = _gamepad.DevicePath,
                LastError = "当前平台不支持 /dev/input/js*"
            });
            return;
        }

        if (CanDrive)
        {
            _logger.LogInformation(
                "手柄已启用：按住按键 {Button}（{Name}）才动，左摇杆前后/左右，右摇杆转身",
                _gamepad.DeadmanButton, ButtonName(_gamepad.DeadmanButton));
        }
        else
        {
            _logger.LogInformation(
                "手柄监听模式：只打印按键/摇杆数据，不驱动机器人（BumiMotion:Enabled={Enabled}，DryRun={DryRun}，MonitorOnly={MonitorOnly}）",
                _motion.Enabled, _motion.DryRun, _gamepad.MonitorOnly);
        }

        _logger.LogInformation(
            "手柄轴映射：前进={Forward}({ForwardName}) 平移={Strafe}({StrafeName}) 转身={Turn}({TurnName}) 使能键={Deadman}({DeadmanName})",
            _gamepad.ForwardAxis, AxisName(_gamepad.ForwardAxis),
            _gamepad.StrafeAxis, AxisName(_gamepad.StrafeAxis),
            _gamepad.TurnAxis, AxisName(_gamepad.TurnAxis),
            _gamepad.DeadmanButton, ButtonName(_gamepad.DeadmanButton));

        // 这台 Xbox 手柄的 2/5 号轴是扳机，静止时就在 −32767（等于打满）；映射到它会让机器人一直动。
        var mappedAxes = new[] { _gamepad.ForwardAxis, _gamepad.StrafeAxis, _gamepad.TurnAxis };
        if (mappedAxes.Contains(2) || mappedAxes.Contains(5))
        {
            _logger.LogWarning(
                "轴映射里包含 2 或 5：在这台手柄上它们是扳机，静止时就在极值，会让机器人一直动。请用 jstest --event {Path} 核对后改成摇杆轴（左=0/1，右=3/4）",
                _gamepad.DevicePath);
        }

        UpdateSnapshot(_snapshot with
        {
            Enabled = true,
            MonitorOnly = _gamepad.MonitorOnly || !CanDrive,
            DevicePath = _gamepad.DevicePath
        });

        while (!stoppingToken.IsCancellationRequested)
        {
            if (!LinuxJoystick.TryOpen(_gamepad.DevicePath, out var joystick, out var error))
            {
                _logger.LogWarning(
                    "打不开手柄 {Path}：{Error}。确认接收器已插好、内核模块已加载（见 docs/xbox-wireless-controller.md），{Delay} 秒后重试",
                    _gamepad.DevicePath, error, ReconnectDelayMs / 1000);
                UpdateSnapshot(_snapshot with { Enabled = true, Connected = false, LastError = error });

                if (!await DelayAsync(ReconnectDelayMs, stoppingToken).ConfigureAwait(false))
                {
                    return;
                }

                continue;
            }

            using var device = joystick!;
            var state = new JoystickState();
            _logger.LogInformation("手柄已连接：{Path}（{Mode}）", _gamepad.DevicePath, CanDrive ? "驱动模式" : "监听模式");
            UpdateSnapshot(_snapshot with { Enabled = true, Connected = true, LastError = null });

            var reader = Task.Run(() => ReadEvents(device, state, stoppingToken), CancellationToken.None);
            try
            {
                while (!stoppingToken.IsCancellationRequested && !reader.IsCompleted)
                {
                    Apply(state);
                    await Task.Delay(TickMs, stoppingToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                // 正常退出
            }
            finally
            {
                _motion.Stop("手柄遥控结束");
                device.Dispose();
                UpdateSnapshot(_snapshot with { Connected = false });
                await Task.WhenAny(reader, Task.Delay(1000, CancellationToken.None)).ConfigureAwait(false);
            }

            if (!stoppingToken.IsCancellationRequested)
            {
                _logger.LogWarning("手柄已断开（或读取出错），{Delay} 秒后重试", ReconnectDelayMs / 1000);
                if (!await DelayAsync(ReconnectDelayMs, stoppingToken).ConfigureAwait(false))
                {
                    return;
                }
            }
        }
    }

    private void ReadEvents(LinuxJoystick device, JoystickState state, CancellationToken stoppingToken)
    {
        try
        {
            while (!stoppingToken.IsCancellationRequested && device.TryReadEvent(out var evt))
            {
                state.Apply(evt);
            }
        }
        catch (Exception ex)
        {
            if (!stoppingToken.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "读手柄事件失败");
            }
        }
    }

    private void Apply(JoystickState state)
    {
        var age = Environment.TickCount64 - state.LastEventTicks;
        var command = state.Map(_gamepad);
        var deadman = state.DeadmanPressed(_gamepad);

        LogInputChanges(state);

        if (age > StaleMs)
        {
            // 接收器掉线时既没有按键事件也没有 EOF，只能靠"多久没数据"判断。
            if (CanDrive)
            {
                _motion.Stop("手柄数据超时");
            }

            UpdateSnapshot(Snapshot with { LastEventAgeMs = age, Deadman = false, X = 0, Y = 0, Z = 0 });
            return;
        }

        var snapshot = Snapshot with
        {
            LastEventAgeMs = age,
            Deadman = deadman,
            X = command.X,
            Y = command.Y,
            Z = command.Z,
            Axes = state.Snapshot().Axes,
            Buttons = state.Snapshot().Buttons
        };

        if (!CanDrive)
        {
            UpdateSnapshot(snapshot);
            return;
        }

        if (!deadman)
        {
            _motion.Stop("手柄 deadman 键松开");
            UpdateSnapshot(snapshot);
            return;
        }

        var outcome = _motion.Hold(command.X, command.Y, command.Z);
        if (!outcome.Success && !_holdFailureLogged)
        {
            _holdFailureLogged = true;
            _logger.LogWarning("手柄运动未生效：{Message}", outcome.Message);
        }

        UpdateSnapshot(snapshot);
    }

    /// <summary>
    /// 把按键变化立即打出来；摇杆按 250 ms 节流、且变化超过阈值才打，避免刷屏。
    /// </summary>
    private void LogInputChanges(JoystickState state)
    {
        var (axes, buttons) = state.Snapshot();

        for (var i = 0; i < buttons.Length; i++)
        {
            if (buttons[i] == _loggedButtons[i])
            {
                continue;
            }

            _loggedButtons[i] = buttons[i];
            _logger.LogInformation("手柄按键 {Button}（#{Index}）{Action}", ButtonName(i), i, buttons[i] ? "按下" : "松开");
        }

        var now = Environment.TickCount64;
        if (now - _lastAxisLogTicks < AxisLogIntervalMs)
        {
            return;
        }

        var maxDelta = 0;
        for (var i = 0; i < axes.Length; i++)
        {
            var delta = Math.Abs(axes[i] - _loggedAxes[i]);
            if (delta > maxDelta)
            {
                maxDelta = delta;
            }
        }

        if (maxDelta < AxisLogThreshold)
        {
            return;
        }

        Array.Copy(axes, _loggedAxes, axes.Length);
        _lastAxisLogTicks = now;

        var text = string.Join(
            " ",
            axes.Select((value, index) => $"{AxisName(index)}={value}"));
        var deadman = _gamepad.DeadmanButton >= 0 && _gamepad.DeadmanButton < buttons.Length && buttons[_gamepad.DeadmanButton];
        var command = GamepadMapper.Map(axes, buttons, _gamepad);
        _logger.LogInformation(
            "手柄摇杆 {Axes} | 使能键 {Deadman} {Button}={State} | 映射 x={X:0.00} y={Y:0.00} z={Z:0.00}{Mode}",
            text,
            _gamepad.DeadmanButton,
            ButtonName(_gamepad.DeadmanButton),
            deadman ? "按住" : "松开",
            command.X,
            command.Y,
            command.Z,
            CanDrive ? string.Empty : "（监听模式，不驱动）");
    }

    private static string AxisName(int index) => index < AxisNames.Length ? AxisNames[index] : index.ToString();

    private static string ButtonName(int index) => index < ButtonNames.Length ? ButtonNames[index] : index.ToString();

    private void UpdateSnapshot(GamepadSnapshot snapshot)
    {
        lock (_gate)
        {
            _snapshot = snapshot;
        }
    }

    private static async Task<bool> DelayAsync(int milliseconds, CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(milliseconds, stoppingToken).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }
}

/// <summary>手柄实时状态快照，供 <c>GET /api/robot/gamepad</c> 与日志诊断使用。</summary>
public sealed record GamepadSnapshot(
    bool Enabled,
    bool MonitorOnly,
    bool Connected,
    string DevicePath,
    string? LastError,
    long LastEventAgeMs,
    bool Deadman,
    double X,
    double Y,
    double Z,
    IReadOnlyList<short> Axes,
    IReadOnlyList<bool> Buttons)
{
    public static readonly GamepadSnapshot Off = new(
        false, false, false, string.Empty, null, -1, false, 0, 0, 0, Array.Empty<short>(), Array.Empty<bool>());
}
