namespace Verdure.Assistant.Bumi;

/// <summary>
/// 机器人运动开关与安全上限（配置节 <c>BumiMotion</c>）。
/// </summary>
/// <remarks>
/// 这段代码能让 17 kg 的人形机器人走起来，所以默认 <see cref="Enabled"/> 为 <c>false</c>：
/// 只有在机器人上把配置改成 <c>true</c> 并重启服务，语音/手柄指令才会真正发出去。
/// 代码里另有一套硬上限（见 <c>BumiMotionService</c>），即使配置写错也不会超过它们。
/// </remarks>
public sealed class BumiMotionOptions
{
    /// <summary>运动总开关。默认关闭；关闭时所有运动指令都只返回一句提示，不调用 SDK。</summary>
    public bool Enabled { get; set; }

    /// <summary>
    /// 模拟模式：不碰 SDK，但工具照常"成功"，把指令写进日志并返回模拟结果。
    /// 用来在没有运动条件（或调试语音链路）时验证大模型到底发了什么指令。
    /// </summary>
    public bool DryRun { get; set; }

    /// <summary>
    /// 前进/后退/平移的速度上限（<c>PublishCmd</c> 的 x、y）。硬上限 0.5。
    /// </summary>
    /// <remarks>
    /// 实测（2026-12-01，Bumi EDU）：workmode 2 下 <c>x=0.2</c> 只有 0.03–0.07 rad 的关节微动（只调重心、不迈步），
    /// <c>x=0.5</c> 时关节位移 0.35 rad（约 20°）并真的向前走了几步。所以默认取接近满速的 0.45，
    /// **速度太小等于机器人不动**，这是这台机器人的行走死区，不是指令没发出去。
    /// </remarks>
    public double MaxLinear { get; set; } = 0.45;

    /// <summary>转身速度上限（<c>PublishCmd</c> 的 z）。硬上限 0.6。</summary>
    public double MaxTurn { get; set; } = 0.35;

    /// <summary>单条语音指令最长走多久。硬上限 3 秒。</summary>
    public double MaxDurationSeconds { get; set; } = 1.5;

    /// <summary>手柄一直按住时最长连续运动多久（防止按键卡住）。硬上限 30 秒。</summary>
    public double MaxHoldSeconds { get; set; } = 10.0;

    /// <summary>发布频率。官方要求两次 <c>PublishCmd</c> 至少间隔 2 ms，所以最高 500 Hz；这里上限取 200 Hz。</summary>
    public int PublishHz { get; set; } = 100;

    /// <summary>等待 <c>HighController.Init()</c> 的时间。运控没就绪时它会一直阻塞。</summary>
    public int InitTimeoutSeconds { get; set; } = 15;

    /// <summary>
    /// 停车后继续发零速度的时间。走路时松手/断联后，靠这段"零速站定"让步态收住（站立）。
    /// 注意这不是 workmode 30（失能），失能会让机器人直接瘫倒。
    /// </summary>
    public int SettleMs { get; set; } = 1500;

    /// <summary>下发动作前先发多久的 Default，让发布流稳定下来（实测动作要在连续流里发）。</summary>
    public int ActionPreDelayMs { get; set; } = 500;

    /// <summary>触发动作后禁止摇杆驱动的时长，避免动作执行中被速度指令打断。</summary>
    public int ActionLockoutMs { get; set; } = 6000;

    /// <summary>两次动作之间的最小间隔。</summary>
    public int ActionCooldownMs { get; set; } = 3000;

    /// <summary>
    /// 发速度时带的 action。<c>default</c> = <see cref="Noetix.Sdk.Bumi.ControlCmd.Default"/>（空闲），
    /// <c>walk</c> = 开始驱动时先补一次 <see cref="Noetix.Sdk.Bumi.ControlCmd.Walk"/>，之后发 Default + 速度。
    /// </summary>
    /// <remarks>
    /// 官方 <c>example_high.cpp</c> 的做法：<c>action = DEFAULT; x = axes[1]; yaw = axes[0];</c>
    /// 并在按 LB+X 时发一次 <c>ControlCmd::WALK</c>。实测（2026-12-01）只发 <c>Default + 速度</c> 时
    /// 关节只有 0.04–0.07 rad 的微动、不迈步，所以这里按官方流程在开始驱动时补一次 Walk。
    /// </remarks>
    public string DriveAction { get; set; } = "walk";

    public BumiGamepadOptions Gamepad { get; set; } = new();
}

/// <summary>
/// Xbox 手柄遥控（配置节 <c>BumiMotion:Gamepad</c>）。
/// </summary>
/// <remarks>
/// 手柄节点在算力板上是 <c>/dev/input/js0</c>（无线接收器的内核模块见 docs/xbox-wireless-controller.md）。
/// 轴号和按键号因驱动而异，第一次接上后请用 <c>jstest --event /dev/input/js0</c> 核对再改这里的值。
/// </remarks>
public sealed class BumiGamepadOptions
{
    /// <summary>是否启用手柄；启用后即使运动总开关关闭也会读取并打印按键/摇杆数据。</summary>
    public bool Enabled { get; set; }

    /// <summary>只监听不驱动：读手柄、打日志、更新状态接口，但永远不发运动指令。</summary>
    public bool MonitorOnly { get; set; }

    public string DevicePath { get; set; } = "/dev/input/js0";

    /// <summary>deadman（使能）键：按住才动，松开立刻停。xpad 默认 5 = RB。</summary>
    public int DeadmanButton { get; set; } = 5;

    /// <summary>前进/后退用的轴，默认左摇杆 Y。</summary>
    public int ForwardAxis { get; set; } = 1;

    /// <summary>左右平移用的轴，默认左摇杆 X。</summary>
    public int StrafeAxis { get; set; } = 0;

    /// <summary>转身用的轴。实测这台 Xbox 手柄（xone 驱动）是 3（右摇杆 X）：2/5 是扳机，静止时在 ±32767。</summary>
    public int TurnAxis { get; set; } = 3;

    /// <summary>多数手柄向上推是负值，所以前进轴默认取反。</summary>
    public bool InvertForward { get; set; } = true;

    /// <summary>摇杆死区（归一化后）。</summary>
    public double Deadzone { get; set; } = 0.15;

    /// <summary>手柄的速度上限，通常比语音更小。</summary>
    public double MaxLinear { get; set; } = 0.45;

    public double MaxTurn { get; set; } = 0.4;

    /// <summary>每次采样把运动窗口往后延这么久；松手或接收器掉线后最多这么久就停。</summary>
    public int HoldMs { get; set; } = 400;

    /// <summary>
    /// RB + A/B/X/Y 的动作映射：键名（A/B/X/Y 或按键号）→ 动作名（见 <see cref="RobotActionCatalog"/>）。
    /// 留空表示该键不绑动作。默认只绑三个上身动作，舞蹈等高风险动作不开放。
    /// </summary>
    public Dictionary<string, string> Actions { get; set; } = new(StringComparer.OrdinalIgnoreCase)
    {
        ["A"] = "swing",
        ["B"] = "cheer",
        ["X"] = "shake",
    };
}

/// <summary>摄像头/识图配置（配置节 <c>BumiCamera</c>）。</summary>
public sealed class BumiCameraOptions
{
    /// <summary>是否订阅脱敏视频流并注册拍照工具。</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>JPEG 质量（1–100）。</summary>
    public int JpegQuality { get; set; } = 80;

    /// <summary>等一帧新画面的最长时间。</summary>
    public int FrameTimeoutMs { get; set; } = 3000;

    /// <summary>
    /// 小智识图接口（实测可用路径是 <c>http://api.xiaozhi.me/vision/explain</c>，不需要令牌；
    /// 旧的 <c>/mcp/vision/explain</c> 已返回 404）。只在小智服务端调用 <c>self.camera.take_photo</c> 时使用；
    /// 也可以改成任意兼容的 multipart 接口。留空则拍照可用、识图不可用。
    /// </summary>
    public string ExplainUrl { get; set; } = "http://api.xiaozhi.me/vision/explain";

    /// <summary>识图接口的 Bearer 令牌；当前小智接口不需要。填了就会带上，不要提交到仓库。</summary>
    public string ExplainToken { get; set; } = string.Empty;
}
