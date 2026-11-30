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
internal sealed class GamepadTeleopService : BackgroundService
{
    private const int TickMs = 100;
    private const int StaleMs = 1000;
    private const int ReconnectDelayMs = 5000;

    private readonly BumiMotionService _motion;
    private readonly BumiMotionOptions _options;
    private readonly ILogger<GamepadTeleopService> _logger;

    private bool _holdFailureLogged;

    public GamepadTeleopService(
        BumiMotionService motion,
        IOptions<BumiMotionOptions> options,
        ILogger<GamepadTeleopService> logger)
    {
        _motion = motion;
        _options = options.Value;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var gamepad = _options.Gamepad;
        if (!gamepad.Enabled)
        {
            _logger.LogInformation("手柄遥控未启用（BumiMotion:Gamepad:Enabled=false）");
            return;
        }

        if (!_motion.Enabled)
        {
            _logger.LogWarning("手柄已配置，但运动总开关 BumiMotion:Enabled 是关闭的，手柄不会让机器人动");
            return;
        }

        if (!OperatingSystem.IsLinux())
        {
            _logger.LogWarning("手柄遥控只能在机器人（Linux）上运行，当前平台已跳过");
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            if (!LinuxJoystick.TryOpen(gamepad.DevicePath, out var joystick, out var error))
            {
                _logger.LogWarning(
                    "打不开手柄 {Path}：{Error}。确认接收器已插好、内核模块已加载（见 docs/xbox-wireless-controller.md），{Delay} 秒后重试",
                    gamepad.DevicePath, error, ReconnectDelayMs / 1000);
                if (!await DelayAsync(ReconnectDelayMs, stoppingToken).ConfigureAwait(false))
                {
                    return;
                }

                continue;
            }

            using var device = joystick!;
            var state = new JoystickState();
            _logger.LogInformation("手柄已连接：{Path}，按住按键 {Button} 让机器人动", gamepad.DevicePath, gamepad.DeadmanButton);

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
        var gamepad = _options.Gamepad;
        if (Environment.TickCount64 - state.LastEventTicks > StaleMs)
        {
            // 接收器掉线时既没有按键事件也没有 EOF，只能靠"多久没数据"判断。
            _motion.Stop("手柄数据超时");
            return;
        }

        var command = state.Map(gamepad);
        if (!state.DeadmanPressed(gamepad))
        {
            _motion.Stop("手柄 deadman 键松开");
            return;
        }

        var outcome = _motion.Hold(command.X, command.Y, command.Z);
        if (!outcome.Success && !_holdFailureLogged)
        {
            _holdFailureLogged = true;
            _logger.LogWarning("手柄运动未生效：{Message}", outcome.Message);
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
