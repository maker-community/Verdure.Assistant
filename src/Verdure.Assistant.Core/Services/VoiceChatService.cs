using Microsoft.Extensions.Logging;
using System.Text.Json;
using System.Threading.Channels;
using Verdure.Assistant.Core.Constants;
using Verdure.Assistant.Core.Events;
using Verdure.Assistant.Core.Interfaces;
using Verdure.Assistant.Core.Models;
using Verdure.Assistant.Core.Services.MCP;

namespace Verdure.Assistant.Core.Services;

/// <summary>
/// 语音聊天服务实现
/// </summary>
public class VoiceChatService : IVoiceChatService
{
    private readonly ILogger<VoiceChatService>? _logger;
    private readonly IConfigurationService _configurationService;
    private readonly ISharedAudioRecorder _audioStreamManager;
    private readonly ICommunicationClient? _communicationClient;
    private readonly IAudioPlayer? _audioPlayer;
    private readonly IAudioCodec? _audioCodec;
    private VerdureConfig? _config;
    private bool _isVoiceChatActive;
    private string _sessionId = Guid.NewGuid().ToString();

    // Device state management - 简化为只需要监听模式和保持监听标志
    private ListeningMode _listeningMode = ListeningMode.Manual;

    private bool _keepListening = false;
    // State machine for conversation logic
    private ConversationStateMachine? _stateMachine;
    private ConversationStateMachineContext? _stateMachineContext;

    private readonly ILoggerFactory? _loggerFactory;
    private bool _disposed;
    private bool _initialized;
    private readonly SemaphoreSlim _initLock = new(1, 1);

    // 连接阶段取消：离开 Connecting 状态时立即取消正在进行的连接，避免状态机被卡住的连接拖住
    private CancellationTokenSource? _connectCts;

    // 唤醒词去抖：同一次唤醒在短时间内只处理一次
    private DateTime _lastKeywordHandledUtc = DateTime.MinValue;
    private static readonly TimeSpan KeywordDebounce = TimeSpan.FromMilliseconds(1200);

    // 麦克风数据发送队列：保证编码/发送严格按采集顺序进行（原先每帧一个 async void，帧可能乱序）
    private Channel<byte[]>? _audioSendChannel;
    private CancellationTokenSource? _audioSendCts;
    private Task? _audioSendTask;

    /// <summary>
    /// 暴露状态机供外部直接访问，实现状态事件的直接订阅
    /// </summary>
    public ConversationStateMachine? StateMachine => _stateMachine;

    // Direct interrupt service management (replaces EnhancedInterruptManager)
    private readonly Interrupt.InterruptService _interruptService;

    // Interrupt sources - directly managed by VoiceChatService
    private Interrupt.Sources.ManualInterruptSource? _manualSource;
    private Interrupt.Sources.VoiceActivityInterruptSource? _vadSource;
    private Interrupt.Sources.HotkeyInterruptSource? _hotkeySource;
    private Interrupt.Sources.ApiInterruptSource? _apiSource;

    // Music playback state for VAD control
    private bool _isMusicPlaying = false;
    private readonly IMusicPlayerService? _musicPlayerService;

    // Keyword spotting service (Microsoft Cognitive Services based)
    private IKeywordSpottingService _keywordSpottingService;
    private bool _keywordDetectionEnabled = false;

    private readonly McpServer _mcpServer;


    public event EventHandler<bool>? VoiceChatStateChanged;
    public event EventHandler<ChatMessage>? MessageReceived;
    public event EventHandler<string>? ErrorOccurred;

    // Device state events
    public event EventHandler<DeviceState>? DeviceStateChanged;
    public event EventHandler<ListeningMode>? ListeningModeChanged;

    // Protocol message events
    public event EventHandler<MusicMessage>? MusicMessageReceived;
    public event EventHandler<SystemStatusMessage>? SystemStatusMessageReceived;
    public event EventHandler<LlmMessage>? LlmMessageReceived;
    public event EventHandler<TtsMessage>? TtsStateChanged;

    // 服务端下发的识图接口（MCP initialize 的 capabilities.vision）
    public event EventHandler<VisionCapabilityEventArgs>? VisionCapabilityReceived;

    public bool IsVoiceChatActive => _isVoiceChatActive;
    public bool IsConnected => _communicationClient?.IsConnected ?? false;

    // Auto dialogue mode properties
    public bool KeepListening
    {
        get => _keepListening;
        set
        {
            if (_keepListening != value)
            {
                _keepListening = value;
                if (_stateMachine != null)
                {
                    _stateMachine.KeepListening = value;
                }
                _logger?.LogInformation("Keep listening mode changed: {KeepListening}", value);

                if (value)
                {
                    SetListeningMode(ListeningMode.AlwaysOn);
                }
                else
                {
                    SetListeningMode(ListeningMode.Manual);
                }
            }
        }
    }
    /// <summary>
    /// 当前设备状态 - 直接从状态机获取，简化状态管理
    /// </summary>
    public DeviceState CurrentState => _stateMachine?.CurrentState ?? DeviceState.Idle;

    /// <summary>
    /// 旧设备状态 - 直接从状态机获取
    /// </summary>
    public DeviceState PreviousState => _stateMachine?.PreviousState ?? DeviceState.Idle;

    /// <summary>
    /// 连接服务器的超时时间
    /// </summary>
    public TimeSpan ConnectTimeout { get; set; } = TimeSpan.FromSeconds(15);

    private ILogger<T>? CreateLogger<T>() => _loggerFactory?.CreateLogger<T>();

    #region 构造函数和初始化
    public VoiceChatService(IConfigurationService configurationService,
        IKeywordSpottingService keywordSpottingService,
        ISharedAudioRecorder audioStreamManager,
        IAudioPlayer audioPlayer,
        McpServer mcpServer,
        IMusicPlayerService? musicPlayerService = null,
        ILogger<VoiceChatService>? logger = null,
        ILoggerFactory? loggerFactory = null)
    {
        _configurationService = configurationService;
        _audioStreamManager = audioStreamManager;
        _logger = logger;
        _loggerFactory = loggerFactory;
        _musicPlayerService = musicPlayerService;

        // 初始化音频编解码器 - 使用OpusSharp
        _audioCodec = new OpusSharpAudioCodec();
        // 初始化音频录制和播放
        _audioPlayer = audioPlayer;

        _audioStreamManager.DataAvailable += OnAudioDataReceived;
        _audioPlayer.PlaybackStopped += OnAudioPlaybackStopped;
        // 初始化通信客户端
        _communicationClient = new WebSocketClient(_configurationService, _logger);

        // 订阅WebSocket专有的事件
        if (_communicationClient is WebSocketClient wsClient)
        {
            // 使用新的统一事件系统
            wsClient.WebSocketEventOccurred += OnWebSocketEventOccurred;
        }

        _keywordSpottingService = keywordSpottingService;

        // 订阅关键词检测事件
        _keywordSpottingService.KeywordDetected += OnKeywordDetected;
        _keywordSpottingService.ErrorOccurred += OnKeywordDetectionError;

        _logger?.LogInformation("关键词唤醒服务已设置");

        _mcpServer = mcpServer;

        // Initialize direct interrupt service management (replaces EnhancedInterruptManager)
        _interruptService = new Interrupt.InterruptService(CreateLogger<Interrupt.InterruptService>());
        _interruptService.InterruptOccurred += OnInterruptOccurred;

        // Initialize music player service if provided
        if (_musicPlayerService != null)
        {
            _musicPlayerService.PlaybackStateChanged += OnMusicPlaybackStateChanged;
            _logger?.LogInformation("MusicPlayerService set for music interruption handling");
        }
        else
        {
            _logger?.LogWarning("MusicPlayerService not provided - music interruption handling disabled");
        }

        // Initialize state machine
        InitializeStateMachine();
    }

    private void InitializeStateMachine()
    {
        _stateMachine = new ConversationStateMachine(CreateLogger<ConversationStateMachine>()) { KeepListening = _keepListening };
        _stateMachineContext = new ConversationStateMachineContext(_stateMachine, CreateLogger<ConversationStateMachineContext>())
        {
            ConnectingTimeout = ConnectTimeout + TimeSpan.FromSeconds(10),
            // Set up state machine actions
            OnEnterListening = async () =>
                {
                    await StartListeningInternalAsync();
                },

            OnExitListening = async () =>
                {
                    await StopListeningInternalAsync();
                },

            OnEnterSpeaking = async () =>
                {
                    // 进入说话状态 - 保持录音以检测用户打断
                    // 不需要停止录音，继续监听用户的打断
                    _logger?.LogDebug("进入说话状态，保持录音以检测打断");
                    await Task.CompletedTask;
                },

            OnExitSpeaking = async () =>
                {
                    await StopSpeakingInternalAsync();
                },

            OnEnterIdle = async () =>
                {
                    await EnterIdleStateAsync();
                },

            OnEnterConnecting = async () =>
                {
                    await EnterConnectingStateAsync();
                }
        };

        // Subscribe to state changes to sync with legacy state property
        _stateMachine.StateChanged += OnStateMachineStateChanged;
    }

    /// <summary>
    /// Initialize interrupt sources directly in VoiceChatService (replaces EnhancedInterruptManager)
    /// </summary>
    private async Task InitializeInterruptSources()
    {
        try
        {
            _logger?.LogInformation("Initializing interrupt sources directly in VoiceChatService...");

            // Create and register interrupt sources
            _manualSource = new Interrupt.Sources.ManualInterruptSource(CreateLogger<Interrupt.Sources.ManualInterruptSource>());
            _interruptService.RegisterInterruptSource(_manualSource);

            // Hotkey interrupt source
            //_hotkeySource = new Interrupt.Sources.HotkeyInterruptSource(
            //    Microsoft.Extensions.Logging.LoggerFactory.Create(builder => { }).CreateLogger<Interrupt.Sources.HotkeyInterruptSource>());
            //_interruptService.RegisterInterruptSource(_hotkeySource);

            // API interrupt source
            _apiSource = new Interrupt.Sources.ApiInterruptSource(CreateLogger<Interrupt.Sources.ApiInterruptSource>());
            _interruptService.RegisterInterruptSource(_apiSource);

            // Voice activity interrupt source with proper configuration (optional, based on config)
            if (_config?.EnableVoice == true)
            {
                var vadConfig = new Interrupt.Sources.VoiceActivityInterruptSource.VadConfiguration
                {
                    EnergyThreshold = 0.001f,
                    MinVoiceFrames = 3,
                    MinSilenceFrames = 10,
                    MinVoiceDurationMs = 100f,
                    MaxSilenceDurationMs = 500f,
                    DebugOutput = _logger?.IsEnabled(LogLevel.Debug) ?? false
                };

                _vadSource = new Interrupt.Sources.VoiceActivityInterruptSource(
                    _audioStreamManager,
                    this,
                    vadConfig,
                    CreateLogger<Interrupt.Sources.VoiceActivityInterruptSource>());
                _interruptService.RegisterInterruptSource(_vadSource);
            }

            // Start all interrupt sources
            await _interruptService.StartAllAsync();

            _logger?.LogInformation("Interrupt sources initialized successfully");
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Failed to initialize interrupt sources");
            throw;
        }
    }


    public async Task InitializeAsync(VerdureConfig config)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        await _initLock.WaitAsync().ConfigureAwait(false);
        try
        {
            _config = config;

            // 将配置传递给关键词检测服务
            _keywordSpottingService?.SetConfig(config);

            // OTA 检查依赖网络，失败/超时不应阻止语音功能启动
            await TryCheckOtaAsync().ConfigureAwait(false);

            if (_initialized)
            {
                // 重复初始化（例如界面上的"连接"按钮）：只确保唤醒词检测在运行
                _logger?.LogDebug("语音聊天服务已初始化，仅刷新唤醒词检测");
                await EnsureKeywordDetectionRunningAsync().ConfigureAwait(false);
                return;
            }

            // 启动连续音频录制（直到 DisconnectAsync/程序关闭才停止）
            if (_config.EnableVoice && _audioStreamManager != null)
            {
                _logger?.LogInformation("启动连续音频录制模式...");
                await _audioStreamManager.StartRecordingAsync(_config.AudioSampleRate, _config.AudioChannels).ConfigureAwait(false);
                _logger?.LogInformation("连续音频录制已启动，音频数据将根据状态机决定是否传输");

                StartAudioSendLoop();

                _logger?.LogInformation("正在初始化中断源...");
                await InitializeInterruptSources().ConfigureAwait(false);
            }

            _initialized = true;
            _logger?.LogInformation("语音聊天服务初始化完成");

            // 启动关键词唤醒检测（对应py-xiaozhi的_start_wake_word_detector调用）
            await EnsureKeywordDetectionRunningAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _stateMachine?.RequestTransition(ConversationTrigger.ConnectionFailed, $"Initialization failed: {ex.Message}");
            _logger?.LogError(ex, "初始化语音聊天服务失败");
            ErrorOccurred?.Invoke(this, $"初始化失败: {ex.Message}");
            throw;
        }
        finally
        {
            _initLock.Release();
        }
    }

    private async Task TryCheckOtaAsync()
    {
        try
        {
            await _configurationService.CheckOtaUpdateAsync().WaitAsync(TimeSpan.FromSeconds(15)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "OTA 检查失败，继续使用本地配置启动");
        }
    }

    private async Task EnsureKeywordDetectionRunningAsync()
    {
        if (_keywordSpottingService == null)
        {
            return;
        }

        if (!_config.EnableLocalKeywordSpotting)
        {
            // 用机器人自带的唤醒词时不需要本地 KWS，也不需要 ModelFiles。
            _logger?.LogInformation("本地关键词唤醒已关闭，唤醒由外部提供（例如机器人自带的唤醒词）");
            return;
        }

        if (_keywordSpottingService.IsRunning || _keywordSpottingService.IsPaused)
        {
            _keywordDetectionEnabled = true;
            ApplyKeywordPolicy(CurrentState);
            return;
        }

        _logger?.LogInformation("正在启动关键词唤醒检测...");
        await StartKeywordDetectionAsync().ConfigureAwait(false);
        ApplyKeywordPolicy(CurrentState);
    }

    /// <summary>
    /// 断开连接并停止所有音频相关后台工作，但保持服务可再次 <see cref="InitializeAsync"/>。
    /// 这是界面"断开"按钮应该调用的方法（不要对单例服务调用 Dispose）。
    /// </summary>
    public async Task DisconnectAsync()
    {
        if (_disposed)
        {
            return;
        }

        await _initLock.WaitAsync().ConfigureAwait(false);
        try
        {
            _logger?.LogInformation("正在断开语音聊天服务...");

            // 先清除初始化标志，避免 ForceIdle 触发的 EnterIdle 把唤醒词检测又拉起来
            _initialized = false;
            KeepListening = false;
            _stateMachine?.RequestTransition(ConversationTrigger.ForceIdle, "Disconnect requested");

            if (_stateMachineContext != null)
            {
                try { await _stateMachineContext.WaitForIdleAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false); }
                catch (TimeoutException ex) { _logger?.LogWarning(ex, "等待状态机退出当前状态超时，继续断开"); }
            }

            await StopKeywordDetectionAsync().ConfigureAwait(false);

            try { await _interruptService.StopAllAsync().ConfigureAwait(false); }
            catch (Exception ex) { _logger?.LogDebug(ex, "停止中断源时出现警告"); }

            // 打断源需要在下次初始化时重新创建
            foreach (var source in _interruptService.GetAllInterruptSources().ToArray())
            {
                _interruptService.UnregisterInterruptSource(source.Name);
            }
            _manualSource = null;
            _apiSource = null;
            _vadSource = null;

            await StopAudioSendLoopAsync().ConfigureAwait(false);

            if (_communicationClient != null)
            {
                try { await _communicationClient.DisconnectAsync().ConfigureAwait(false); }
                catch (Exception ex) { _logger?.LogDebug(ex, "断开通信客户端时出现警告"); }
            }

            if (_audioStreamManager?.IsRecording == true)
            {
                try { await _audioStreamManager.StopRecordingAsync().ConfigureAwait(false); }
                catch (Exception ex) { _logger?.LogWarning(ex, "停止录音时出现警告"); }
            }

            _isVoiceChatActive = false;
            VoiceChatStateChanged?.Invoke(this, false);
            _initialized = false;

            _logger?.LogInformation("语音聊天服务已断开");
        }
        finally
        {
            _initLock.Release();
        }
    }
    #endregion

    public ListeningMode CurrentListeningMode
    {
        get => _listeningMode;
        private set
        {
            if (_listeningMode != value)
            {
                _listeningMode = value;
                _logger?.LogInformation("Listening mode changed to {ListeningMode}", value);
                ListeningModeChanged?.Invoke(this, value);
            }
        }
    }
    public bool IsKeywordDetectionEnabled => _keywordDetectionEnabled;

    /// <summary>
    /// 唤醒词在空闲状态命中时的外部路由：返回 true 表示已处理，不再启动小智对话
    /// </summary>
    public Func<string, Task<bool>>? KeywordInterceptor { get; set; }

    private volatile bool _externalKeywordHold;

    /// <summary>
    /// 外部对话后端（如 DeepSeek 语音）占用麦克风期间暂停/恢复唤醒词识别
    /// </summary>
    public void HoldKeywordDetection(bool hold)
    {
        _externalKeywordHold = hold;
        ApplyKeywordPolicy(CurrentState);
    }


    /// <summary>
    /// 处理状态机状态变化，简化状态同步逻辑
    /// </summary>
    private void OnStateMachineStateChanged(object? sender, StateTransitionEventArgs e)
    {
        // 离开 Connecting 时立即取消仍在进行的连接尝试
        if (e.FromState == DeviceState.Connecting)
        {
            CancelPendingConnect();
        }

        // 唤醒词识别与对话流程协调：对话进行中不占用音频流/不产生重复唤醒
        ApplyKeywordPolicy(e.ToState);

        // 直接转发状态机事件
        DeviceStateChanged?.Invoke(this, e.ToState);

        _logger?.LogDebug("State synchronized from state machine: {FromState} -> {ToState}", e.FromState, e.ToState);
    }

    private void CancelPendingConnect()
    {
        var cts = Interlocked.Exchange(ref _connectCts, null);
        if (cts == null)
        {
            return;
        }

        try { cts.Cancel(); } catch (ObjectDisposedException) { }
    }

    /// <summary>
    /// 根据对话状态暂停/恢复唤醒词识别：
    /// Idle 时识别；连接与聆听时暂停（避免与采集/上传抢音频流并杜绝回声误触发）；
    /// 说话时按 <see cref="VerdureConfig.AllowKeywordInterruptWhileSpeaking"/> 决定是否保留"说唤醒词打断"。
    /// </summary>
    private void ApplyKeywordPolicy(DeviceState state)
    {
        var keyword = _keywordSpottingService;
        if (keyword == null)
        {
            return;
        }

        try
        {
            var shouldRun = !_externalKeywordHold && state switch
            {
                DeviceState.Idle => true,
                DeviceState.Speaking => _config?.AllowKeywordInterruptWhileSpeaking ?? true,
                _ => false
            };

            if (shouldRun)
            {
                if (keyword.IsPaused)
                {
                    keyword.Resume();
                }
            }
            else if (!keyword.IsPaused)
            {
                keyword.Pause();
            }
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "调整唤醒词识别状态时出错 (state: {State})", state);
        }
    }

    /// <summary>
    /// Handle music playback state changes for VAD control
    /// </summary>
    private void OnMusicPlaybackStateChanged(object? sender, Interfaces.MusicPlaybackEventArgs e)
    {
        try
        {
            switch (e.Status.ToLower())
            {
                case "playing":
                    _isMusicPlaying = true;
                    // Enable VAD when music is playing
                    if (_vadSource != null)
                    {
                        _vadSource.IsEnabled = true;
                    }
                    _logger?.LogInformation("Music started playing, VAD interrupt enabled");
                    break;

                case "paused":
                case "stopped":
                case "ended":
                    _isMusicPlaying = false;
                    // Disable VAD when music stops to avoid false positives
                    if (_vadSource != null)
                    {
                        _vadSource.IsEnabled = false;
                    }
                    _logger?.LogInformation("Music stopped, VAD interrupt disabled");
                    break;
            }
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Error handling music playback state change for interruption");
        }
    }

    /// <summary>
    /// Handle interrupt events from the interrupt service (replaces EnhancedInterruptManager logic)
    /// </summary>
    private async void OnInterruptOccurred(object? sender, Interrupt.InterruptEventArgs e)
    {
        try
        {
            _logger?.LogInformation("Processing interrupt: {Type} from {Source} - {Description}",
                e.InterruptType, e.SourceName, e.Description);

            // Check if VAD interrupt should be ignored (only active during music playback)
            if (IsVadInterrupt(e.InterruptType) && !ShouldVadBeActive())
            {
                _logger?.LogDebug("VAD interrupt ignored - not during music playback: {Source}", e.SourceName);
                return;
            }

            var musicWasPlaying = _isMusicPlaying;

            // Stop music playback for all interrupts
            await StopMusicPlayback($"{e.SourceName} interrupt: {e.Description}");

            // Send abort message to WebSocket server (only meaningful when there is a live session)
            if (_communicationClient is WebSocketClient wsClient && wsClient.IsConnected && CurrentState != DeviceState.Idle)
            {
                await wsClient.SendAbortAsync(e.AbortReason);
                _logger?.LogDebug("Sent abort message to server with reason: {Reason}", e.AbortReason);
            }

            // Handle interrupt based on type and current state
            HandleInterruptWithStateMachine(e, musicWasPlaying);

            _logger?.LogInformation("Interrupt processed successfully");
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Failed to process interrupt from {Source}", e.SourceName);
            ErrorOccurred?.Invoke(this, $"打断处理失败: {ex.Message}");
        }
    }

    /// <summary>
    /// Handle interrupt using state machine (centralized interrupt logic).
    /// 具体的"状态 + 打断类型 → 新状态"矩阵由状态机的转换表统一定义，这里只负责补充业务条件。
    /// </summary>
    private void HandleInterruptWithStateMachine(Interrupt.InterruptEventArgs e, bool musicWasPlaying)
    {
        var trigger = IsVadInterrupt(e.InterruptType)
            ? ConversationTrigger.VadInterrupt
            : ConversationTrigger.ManualInterrupt;

        switch (CurrentState)
        {
            case DeviceState.Idle:
                // 空闲时只有"打断了正在播放的音乐"才视为一次唤醒；单纯的手动/API 打断没有对话可打断
                if (!musicWasPlaying)
                {
                    _logger?.LogDebug("Interrupt received in idle state with nothing playing, no action needed");
                    return;
                }
                KeepListening = true;
                break;

            case DeviceState.Speaking:
                // 说话中被打断：接着聆听用户（持续监听）
                KeepListening = true;
                break;
        }

        _stateMachine?.RequestTransition(trigger, $"{e.SourceName} interrupt: {e.Description}");
    }

    /// <summary>
    /// Check if interrupt type is VAD-based
    /// </summary>
    private static bool IsVadInterrupt(string interruptType)
    {
        return interruptType == Interrupt.InterruptTypes.VoiceActivity;
    }

    /// <summary>
    /// Stop music playback (coordination with music service)
    /// </summary>
    private async Task StopMusicPlayback(string reason)
    {
        try
        {
            if (_musicPlayerService != null)
            {
                await _musicPlayerService.StopAsync();
            }
            _logger?.LogInformation("Stopping music playback: {Reason}", reason);

            // Trigger music interruption through manual interrupt
            //await _interruptService.TriggerManualInterruptAsync($"Music interruption: {reason}", 
            //    new { Type = "MusicInterruption", Reason = reason });

            // Note: Actual music stopping should be handled by music service coordination
            // The music service should subscribe to interrupt events or be notified through other means
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Failed to stop music playback");
        }
    }


    /// <summary>
    /// 切换关键词模型
    /// </summary>
    /// <param name="modelFileName">模型文件名</param>
    /// <returns>切换是否成功</returns>
    public async Task<bool> SwitchKeywordModelAsync(string modelFileName)
    {
        if (_keywordSpottingService == null)
        {
            _logger?.LogWarning("关键词检测服务未设置，无法切换模型");
            return false;
        }

        _logger?.LogInformation("正在切换关键词模型为: {ModelFileName}", modelFileName);

        var result = await _keywordSpottingService.SwitchKeywordModelAsync(modelFileName);

        if (result)
        {
            _logger?.LogInformation("关键词模型切换成功");
        }
        else
        {
            _logger?.LogError("关键词模型切换失败");
        }

        return result;
    }

    /// <summary>
    /// 启动关键词唤醒检测（对应py-xiaozhi的_start_wake_word_detector方法）
    /// </summary>
    public async Task<bool> StartKeywordDetectionAsync()
    {
        if (_keywordSpottingService == null)
        {
            _logger?.LogWarning("关键词唤醒服务未设置");
            return false;
        }

        try
        {
            // 检查音频流管理器状态，确保音频流可用
            if (_audioStreamManager != null && !_audioStreamManager.IsRecording)
            {
                _logger?.LogDebug("音频流未激活，尝试启动共享音频流用于关键词检测");
                try
                {
                    await _audioStreamManager.StartRecordingAsync(_config?.AudioSampleRate ?? 16000, _config?.AudioChannels ?? 1);
                    _logger?.LogDebug("共享音频流已启动用于关键词检测");
                }
                catch (Exception ex)
                {
                    _logger?.LogError(ex, "启动共享音频流失败");
                    return false;
                }
            }

            // 使用共享音频流管理器启动关键词检测（对应py-xiaozhi的AudioCodec集成模式）
            var success = await _keywordSpottingService.StartAsync(_audioStreamManager);
            if (success)
            {
                _keywordDetectionEnabled = true;
                _logger?.LogInformation("关键词唤醒检测已启动");
            }
            else
            {
                _logger?.LogError("启动关键词唤醒检测失败");
            }
            return success;
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "启动关键词唤醒检测时发生错误");
            return false;
        }
    }

    /// <summary>
    /// 停止关键词唤醒检测
    /// </summary>
    public async Task StopKeywordDetectionAsync()
    {
        if (_keywordSpottingService != null)
        {
            await _keywordSpottingService.StopAsync();
            _keywordDetectionEnabled = false;
            _logger?.LogInformation("关键词唤醒检测已停止");
        }
    }

    /// <summary>
    /// 关键词检测事件处理（对应py-xiaozhi的_on_wake_word_detected回调）
    /// </summary>
    private async void OnKeywordDetected(object? sender, KeywordDetectedEventArgs e)
    {
        try
        {
            _logger?.LogInformation("检测到关键词: {Keyword} (完整文本: {FullText})", e.Keyword, e.FullText);
            await HandleKeywordDetectedAsync(e.Keyword);
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "处理关键词事件时发生未预期的错误");
        }
    }

    /// <summary>
    /// 处理关键词检测事件（对应py-xiaozhi的_handle_wake_word_detected方法）。
    /// 状态机负责判定各状态下该做什么（Idle→开始对话，Speaking→打断，Listening/Connecting→忽略），
    /// 这里负责去抖、副作用（停止音乐、通知服务器）和 KeepListening 的设置。
    /// </summary>
    private async Task HandleKeywordDetectedAsync(string keyword)
    {
        // 去抖：识别器自身有冷却，但状态切换过程中仍可能收到相邻的重复事件
        var now = DateTime.UtcNow;
        if (now - _lastKeywordHandledUtc < KeywordDebounce)
        {
            _logger?.LogDebug("忽略重复的关键词事件 (距上次 {Elapsed:0}ms)", (now - _lastKeywordHandledUtc).TotalMilliseconds);
            return;
        }

        var state = CurrentState;

        // 外部路由（例如"DeepSeek 对话"后端）：拦截器接手则不再走小智流程
        var interceptor = KeywordInterceptor;
        if (interceptor != null && state == DeviceState.Idle)
        {
            try
            {
                if (await interceptor(keyword).ConfigureAwait(false))
                {
                    _lastKeywordHandledUtc = now;
                    _logger?.LogInformation("关键词 '{Keyword}' 已由外部对话后端处理", keyword);
                    return;
                }
            }
            catch (Exception ex)
            {
                _logger?.LogError(ex, "关键词拦截器执行失败，回退到默认流程");
            }
        }

        switch (state)
        {
            case DeviceState.Idle:
                _lastKeywordHandledUtc = now;
                _logger?.LogInformation("在空闲状态检测到关键词，启动语音对话");
                // 唤醒后保持持续对话，回复结束自动回到聆听
                KeepListening = true;
                await StopMusicPlayback($"keyword '{keyword}'");
                _stateMachine?.RequestTransition(ConversationTrigger.KeywordDetected, $"Keyword '{keyword}' detected in idle state");
                break;

            case DeviceState.Speaking:
                _lastKeywordHandledUtc = now;
                _logger?.LogInformation("在AI说话时检测到关键词，中断当前对话");
                KeepListening = true;
                if (_communicationClient is WebSocketClient wsClient && wsClient.IsConnected)
                {
                    await wsClient.SendAbortAsync(AbortReason.WakeWordDetected);
                }
                _stateMachine?.RequestTransition(ConversationTrigger.KeywordDetected, $"Keyword '{keyword}' detected during speaking - interrupt");
                break;

            default:
                // Connecting / Listening：多半是回声或重复触发，忽略
                _logger?.LogDebug("在状态 {State} 检测到关键词，忽略", state);
                break;
        }
    }

    /// <summary>
    /// 关键词检测错误处理。识别服务内部带有自动重试与退避，这里只做记录并向上层提示。
    /// </summary>
    private void OnKeywordDetectionError(object? sender, string error)
    {
        _logger?.LogWarning("关键词检测错误: {Error}", error);
        ErrorOccurred?.Invoke(this, $"唤醒词检测异常: {error}");
    }


    /// <summary>
    /// Toggle chat state for auto conversation mode (equivalent to Python toggle_chat_state)
    /// </summary>
    public Task ToggleChatStateAsync()
    {
        try
        {
            _logger?.LogInformation("Toggling chat state from {CurrentState}", CurrentState);

            switch (CurrentState)
            {
                case DeviceState.Idle:
                    if (KeepListening)
                    {
                        // When starting auto mode, set keep listening and start listening
                        _stateMachine?.RequestTransition(ConversationTrigger.StartVoiceChat, "Toggle chat state from idle");
                    }
                    break;

                case DeviceState.Listening:
                    // Stop current listening session
                    _stateMachine?.RequestTransition(ConversationTrigger.UserInterrupt, "Toggle chat state - stop listening");
                    break;

                case DeviceState.Speaking:
                    // Abort current speaking
                    _stateMachine?.RequestTransition(ConversationTrigger.UserInterrupt, "Toggle chat state - stop speaking");
                    break;

                case DeviceState.Connecting:
                    _logger?.LogWarning("Cannot toggle chat state while connecting");
                    break;
            }
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Failed to toggle chat state");
            ErrorOccurred?.Invoke(this, $"Failed to toggle chat state: {ex.Message}");
        }

        return Task.CompletedTask;
    }
    /// <summary>
    /// Internal method to start listening (called by state machine)
    /// </summary>
    private async Task StartListeningInternalAsync()
    {
        if (!IsConnected)
        {
            // 理论上 Listening 一定经过 Connecting，这里兜底：没有连接就不要停在 Listening
            _logger?.LogWarning("进入聆听状态但连接不可用，回到空闲");
            _stateMachine?.RequestTransition(ConversationTrigger.ConnectionFailed, DeviceState.Listening, "Not connected when entering Listening");
            return;
        }

        try
        {
            // Send start listen message first
            if (_communicationClient is WebSocketClient wsClient)
            {
                // Determine listening mode based on KeepListening setting
                var mode = KeepListening ? ListeningMode.AutoStop : ListeningMode.Manual;
                await wsClient.SendStartListenAsync(mode);
                _logger?.LogDebug("已发送开始监听消息，模式: {Mode}", mode);
                _logger?.LogDebug("Sent start listen message with mode: {Mode}", mode);
            }

            if (_config?.EnableVoice == true && _audioStreamManager != null)
            {
                // 新逻辑：不启动/停止录制，而是订阅音频数据流来控制数据传输
                _logger?.LogDebug("订阅音频数据流用于WebSocket传输...");

                // 确保音频流正在运行（应该在初始化时已经启动）
                if (!_audioStreamManager.IsRecording)
                {
                    _logger?.LogWarning("发现音频流未运行，尝试重新启动连续录制模式");
                    await _audioStreamManager.StartRecordingAsync(_config.AudioSampleRate, _config.AudioChannels);
                }

                _isVoiceChatActive = true;
                VoiceChatStateChanged?.Invoke(this, true);
                _logger?.LogInformation("Started listening - audio data will be transmitted to WebSocket");
            }
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Failed to start listening");

            // 特殊处理音频流异常
            if (ex.Message.Contains("PortAudio") || ex.Message.Contains("audio") || ex.Message.Contains("stream"))
            {
                _logger?.LogWarning("检测到音频流异常，启动恢复程序...");
                _ = Task.Run(async () =>
                {
                    var recovered = await RecoverFromAudioStreamErrorAsync(ex);
                    if (recovered)
                    {
                        _logger?.LogInformation("音频流异常恢复成功");
                    }
                    else
                    {
                        _logger?.LogError("音频流异常恢复失败");
                    }
                });
            }

            ErrorOccurred?.Invoke(this, $"Failed to start listening: {ex.Message}");
            // Transition back to idle on error
            _stateMachine?.RequestTransition(ConversationTrigger.ForceIdle, "Error in start listening");
        }
    }

    /// <summary>
    /// Internal method to stop listening (called by state machine)
    /// </summary>
    private async Task StopListeningInternalAsync()
    {
        try
        {
            // Send stop listen message first
            if (_communicationClient is WebSocketClient { IsConnected: true } wsClient)
            {
                await wsClient.SendStopListenAsync();
                _logger?.LogDebug("已发送停止监听消息");
            }

            // 新逻辑：不停止录制，只是停止将音频数据发送到WebSocket
            // 音频流继续运行，供关键词检测等其他功能使用
            _logger?.LogDebug("停止音频数据传输到WebSocket，但保持录制运行");

            _isVoiceChatActive = false;
            VoiceChatStateChanged?.Invoke(this, false);

            _logger?.LogInformation("Stopped listening - audio recording continues for other services");
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Failed to stop listening");

            // 确保即使出错也要重置状态
            _isVoiceChatActive = false;
            VoiceChatStateChanged?.Invoke(this, false);

            ErrorOccurred?.Invoke(this, $"Failed to stop listening: {ex.Message}");
        }
    }

    /// <summary>
    /// Internal method to stop speaking (called by state machine)
    /// </summary>
    private async Task StopSpeakingInternalAsync()
    {
        try
        {
            if (_audioPlayer != null)
            {
                await _audioPlayer.StopAsync();
            }

            _logger?.LogInformation("Stopped speaking");
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Failed to stop speaking");
            ErrorOccurred?.Invoke(this, $"Failed to stop speaking: {ex.Message}");
        }
    }

    /// <summary>
    /// Internal method to enter idle state (called by state machine)
    /// </summary>
    private async Task EnterIdleStateAsync()
    {
        try
        {
            if (_disposed || !_initialized)
            {
                return;
            }

            // 暂停/恢复由 ApplyKeywordPolicy 同步完成；这里只需确保识别服务确实在运行
            await EnsureKeywordDetectionRunningAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "进入空闲状态时发生错误");
        }
    }

    /// <summary>
    /// Internal method to enter connecting state (called by state machine).
    /// 已连接时立即完成；否则带超时地建立连接并等待 Hello 握手，结果通过状态机回报。
    /// 离开 Connecting（用户取消、超时看门狗）时会通过 <see cref="_connectCts"/> 立刻中止等待。
    /// </summary>
    private async Task EnterConnectingStateAsync()
    {
        var machine = _stateMachine;
        var client = _communicationClient;

        if (machine == null || client == null)
        {
            machine?.RequestTransition(ConversationTrigger.ConnectionFailed, DeviceState.Connecting, "No communication client");
            return;
        }

        using var cts = new CancellationTokenSource(ConnectTimeout);
        CancelPendingConnect();
        Volatile.Write(ref _connectCts, cts);

        try
        {
            if (!client.IsConnected)
            {
                var connectTask = client.ConnectAsync();
                // WaitAsync 被取消后底层任务仍会失败；显式观察异常，避免触发"未被观察的任务异常"
                _ = connectTask.ContinueWith(
                    t => _logger?.LogDebug("已放弃的连接任务结束: {Error}", t.Exception?.GetBaseException().Message),
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);
                await connectTask.WaitAsync(cts.Token).ConfigureAwait(false);
            }

            if (client.IsConnected)
            {
                machine.RequestTransition(ConversationTrigger.ServerConnected, DeviceState.Connecting, "Connection established");
            }
            else
            {
                machine.RequestTransition(ConversationTrigger.ConnectionFailed, DeviceState.Connecting, "Connection not established");
            }
        }
        catch (OperationCanceledException)
        {
            // 要么调用方已经离开 Connecting（用户取消），要么是连接超时
            if (machine.CurrentState == DeviceState.Connecting)
            {
                _logger?.LogWarning("连接服务器超时 ({Timeout}s)", ConnectTimeout.TotalSeconds);
                ErrorOccurred?.Invoke(this, "连接服务器超时");
                machine.RequestTransition(ConversationTrigger.ConnectionFailed, DeviceState.Connecting, "Connect timeout");
            }

            // 放弃这次尝试：避免连接在后台悄悄完成后留下一个无人使用的会话
            _ = SafeDisconnectAsync();
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "连接服务器失败");
            ErrorOccurred?.Invoke(this, $"连接服务器失败: {ex.Message}");
            machine.RequestTransition(ConversationTrigger.ConnectionFailed, DeviceState.Connecting, $"Connect failed: {ex.Message}");
        }
        finally
        {
            Interlocked.CompareExchange(ref _connectCts, null, cts);
        }
    }

    private async Task SafeDisconnectAsync()
    {
        try
        {
            if (_communicationClient != null && CurrentState == DeviceState.Idle)
            {
                await _communicationClient.DisconnectAsync().ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "清理未完成的连接时出现警告");
        }
    }

    /// <summary>
    /// Set listening mode
    /// </summary>
    private void SetListeningMode(ListeningMode mode)
    {
        CurrentListeningMode = mode;

        switch (mode)
        {
            case ListeningMode.AlwaysOn:
                _keepListening = true;
                break;
            case ListeningMode.Manual:
                _keepListening = false;
                break;
        }
    }

    public Task StartVoiceChatAsync()
    {
        _stateMachine?.RequestTransition(ConversationTrigger.StartVoiceChat, "Manual start voice chat");
        return Task.CompletedTask;
    }

    public Task StopVoiceChatAsync()
    {
        _stateMachine?.RequestTransition(ConversationTrigger.StopVoiceChat, "Manual stop voice chat");
        return Task.CompletedTask;
    }

    /// <summary>
    /// 打断当前对话 - 发送打断消息到服务器
    /// </summary>
    /// <param name="reason">打断原因</param>
    public async Task InterruptAsync(AbortReason reason = AbortReason.UserInterruption)
    {
        try
        {
            _logger?.LogInformation("Interrupting current conversation with reason: {Reason}", reason);

            // 发送打断消息到WebSocket服务器
            if (_communicationClient is WebSocketClient wsClient)
            {
                await wsClient.SendAbortAsync(reason);
                _logger?.LogDebug("Sent abort message to server with reason: {Reason}", reason);
            }

            // Use state machine to handle interrupt
            _stateMachine?.RequestTransition(ConversationTrigger.UserInterrupt, $"Manual interrupt: {reason}");

            _logger?.LogInformation("Conversation interrupted successfully");
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Failed to interrupt conversation");
            ErrorOccurred?.Invoke(this, $"打断对话失败: {ex.Message}");
            throw;
        }
    }

    /// <summary>
    /// 触发API打断 - 直接通过API中断源
    /// </summary>
    /// <param name="endpoint">API端点</param>
    /// <param name="requestData">请求数据</param>
    public void TriggerApiInterrupt(string endpoint, object? requestData = null)
    {
        try
        {
            _logger?.LogInformation("Triggering API interrupt from endpoint: {Endpoint}", endpoint);
            _apiSource?.TriggerApiInterrupt(endpoint, requestData);
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Failed to trigger API interrupt");
        }
    }

    /// <summary>
    /// 触发手动打断
    /// </summary>
    public async Task TriggerManualInterruptAsync(string description, object? data = null)
    {
        await _interruptService.TriggerManualInterruptAsync(description, data);
    }

    /// <summary>
    /// 启用或禁用VAD检测
    /// </summary>
    public async Task SetVADEnabledAsync(bool enabled)
    {
        if (_vadSource != null)
        {
            _vadSource.IsEnabled = enabled;
            if (enabled)
            {
                await _interruptService.ResumeSourceAsync(_vadSource.Name);
                _logger?.LogInformation("VAD interrupt detection enabled");
            }
            else
            {
                await _interruptService.PauseSourceAsync(_vadSource.Name);
                _logger?.LogInformation("VAD interrupt detection disabled");
            }
        }
    }

    /// <summary>
    /// 启用或禁用热键检测
    /// </summary>
    public async Task SetHotkeyEnabledAsync(bool enabled)
    {
        if (_hotkeySource != null)
        {
            _hotkeySource.IsEnabled = enabled;
            if (enabled)
            {
                await _interruptService.ResumeSourceAsync(_hotkeySource.Name);
                _logger?.LogInformation("Hotkey interrupt detection enabled");
            }
            else
            {
                await _interruptService.PauseSourceAsync(_hotkeySource.Name);
                _logger?.LogInformation("Hotkey interrupt detection disabled");
            }
        }
    }

    /// <summary>
    /// 检查VAD是否应该激活（仅在音乐播放时）
    /// </summary>
    public bool ShouldVadBeActive()
    {
        return _isMusicPlaying;
    }

    public async Task SendTextMessageAsync(string text)
    {
        if (!IsConnected || _communicationClient == null) return;

        try
        {
            if (_communicationClient is WebSocketClient wsClient)
            {
                // 官方协议里没有 type:"text"；要让服务端把这段文字当成用户说的话，
                // 只能发 listen state=detect，和唤醒词检测用的是同一条消息。
                await wsClient.SendWakeWordDetectedAsync(text);
            }
            else
            {
                var message = new ChatMessage
                {
                    Type = "text",
                    Content = text,
                    Role = "user",
                    SessionId = _sessionId
                };

                await _communicationClient.SendMessageAsync(message);
            }

            _logger?.LogInformation("发送文本消息: {Text}", text);
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "发送文本消息失败");
            ErrorOccurred?.Invoke(this, $"发送文本消息失败: {ex.Message}");
        }
    }
    /// <summary>
    /// 音频采集回调：只做入队，编码与发送在单独的循环里严格按顺序进行，
    /// 这样采集线程不会被编码/网络拖慢，也不会出现"每帧一个 async void"导致的乱序与异常吞没。
    /// </summary>
    private void OnAudioDataReceived(object? sender, byte[] audioData)
    {
        // 只有在语音聊天激活状态下才发送音频数据；音频录制始终在运行，供关键词检测等功能使用
        if (!_isVoiceChatActive)
        {
            return;
        }

        // 复制一份：录音回调的缓冲区可能在回调返回后被复用
        _audioSendChannel?.Writer.TryWrite((byte[])audioData.Clone());
    }

    private void StartAudioSendLoop()
    {
        if (_audioSendTask is { IsCompleted: false })
        {
            return;
        }

        // 队列满时丢弃最旧的帧：实时语音宁可丢旧帧也不能积压延迟
        _audioSendChannel = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(200)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false
        });
        _audioSendCts = new CancellationTokenSource();

        var reader = _audioSendChannel.Reader;
        var token = _audioSendCts.Token;
        _audioSendTask = Task.Run(() => AudioSendLoopAsync(reader, token));
    }

    private async Task StopAudioSendLoopAsync()
    {
        var channel = _audioSendChannel;
        var cts = _audioSendCts;
        var task = _audioSendTask;
        _audioSendChannel = null;
        _audioSendCts = null;
        _audioSendTask = null;

        channel?.Writer.TryComplete();
        try { cts?.Cancel(); } catch (ObjectDisposedException) { }

        if (task != null)
        {
            try { await task.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); }
            catch (Exception ex) { _logger?.LogDebug(ex, "等待音频发送循环退出时出现警告"); }
        }

        cts?.Dispose();
    }

    private async Task AudioSendLoopAsync(ChannelReader<byte[]> reader, CancellationToken ct)
    {
        var lastErrorReport = DateTime.MinValue;

        try
        {
            await foreach (var audioData in reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                var client = _communicationClient;
                var codec = _audioCodec;
                var config = _config;

                if (!_isVoiceChatActive || client == null || codec == null || config == null || !client.IsConnected)
                {
                    continue;
                }

                try
                {
                    var encodedData = codec.Encode(audioData, config.AudioSampleRate, config.AudioChannels);

                    await client.SendVoiceAsync(new VoiceMessage
                    {
                        Type = "voice",
                        Data = encodedData,
                        SampleRate = config.AudioSampleRate,
                        Channels = config.AudioChannels,
                        Format = config.AudioFormat
                    }).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _logger?.LogError(ex, "处理音频数据失败");

                    // 每帧都会失败时不要刷屏：错误提示与恢复流程最多每 5 秒一次
                    if (DateTime.UtcNow - lastErrorReport < TimeSpan.FromSeconds(5))
                    {
                        continue;
                    }
                    lastErrorReport = DateTime.UtcNow;

                    if (ex.Message.Contains("PortAudio") || ex.Message.Contains("audio") || ex.Message.Contains("stream"))
                    {
                        _logger?.LogWarning("音频数据处理时检测到音频流异常，启动恢复程序...");
                        _ = Task.Run(async () =>
                        {
                            var recovered = await RecoverFromAudioStreamErrorAsync(ex);
                            _logger?.Log(recovered ? LogLevel.Information : LogLevel.Error,
                                "音频数据处理时的音频流异常恢复{Result}", recovered ? "成功" : "失败");
                        });
                    }

                    ErrorOccurred?.Invoke(this, $"处理音频数据失败: {ex.Message}");
                }
            }
        }
        catch (OperationCanceledException)
        {
            // 正常退出
        }
    }

    /// <summary>
    /// 处理音频播放完成事件
    /// </summary>
    private void OnAudioPlaybackStopped(object? sender, EventArgs e)
    {
        try
        {
            // 播放器与外部后端（如 DeepSeek 语音）共用，只有小智处于说话状态时才需要推进状态机
            if (CurrentState != DeviceState.Speaking)
            {
                _logger?.LogDebug("忽略非说话状态下的播放结束事件（状态 {State}）", CurrentState);
                return;
            }

            // 当音频播放完成时，如果在说话状态，切换回空闲/聆听状态（取决于 KeepListening）
            _stateMachine?.RequestTransition(ConversationTrigger.AudioPlaybackCompleted, "Audio playback completed");
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "处理音频播放完成事件失败");
        }
    }

    private async void OnConnectionStateChanged(object? sender, bool isConnected)
    {
        try
        {
            _logger?.LogInformation("连接状态变化: {IsConnected}", isConnected);

            if (isConnected)
            {
                // ServerConnected 由 EnterConnectingStateAsync 在 Hello 握手完成后发出，
                // 这里不能提前切到 Listening，否则会在握手之前就发送 listen 消息
                return;
            }

            if (_communicationClient != null)
            {
                _logger?.LogInformation("连接断开，清理WebSocket连接（断开时状态: {State}）", _stateMachine?.CurrentState);
                await _communicationClient.DisconnectAsync().ConfigureAwait(false);
            }

            // 握手阶段被服务器断开最常见的原因是设备未激活或 Token 无效，给用户一个明确的提示而不是静默回到待命
            if (_stateMachine?.CurrentState == DeviceState.Connecting)
            {
                ErrorOccurred?.Invoke(this, "服务器在握手阶段断开了连接：请确认设置里的 Device ID / Token 正确，并且设备已在 xiaozhi.me 绑定验证码");
            }

            _stateMachine?.RequestTransition(ConversationTrigger.ServerDisconnected, "Connection lost");
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "处理连接状态变化时出错");
        }
    }

    /// <summary>
    /// 统一处理WebSocket事件 - 简化事件处理逻辑
    /// </summary>
    private void OnWebSocketEventOccurred(object? sender, WebSocketEventArgs e)
    {
        try
        {
            _logger?.LogDebug("WebSocket event received: {Trigger}", e.Trigger);

            switch (e.Trigger)
            {
                case WebSocketEventTrigger.ConnectionEstablished:
                    if (e is ConnectionEventArgs connectionEstablished)
                        OnConnectionStateChanged(this, true);
                    break;
                case WebSocketEventTrigger.ConnectionLost:
                    if (e is ConnectionEventArgs connectionLost)
                        OnConnectionStateChanged(this, false);
                    break;
                case WebSocketEventTrigger.ConnectionError:
                    if (e is ConnectionEventArgs connectionError)
                        OnConnectionStateChanged(this, false);
                    break;
                case WebSocketEventTrigger.TtsStarted:
                    if (e is TtsEventArgs ttsStarted)
                        HandleTtsStarted(ttsStarted);
                    break;

                case WebSocketEventTrigger.TtsStopped:
                    if (e is TtsEventArgs ttsStopped)
                        HandleTtsStopped(ttsStopped);
                    break;

                case WebSocketEventTrigger.TtsSentenceStarted:
                    if (e is TtsEventArgs ttsSentenceStarted)
                        HandleTtsSentenceStarted(ttsSentenceStarted);
                    break;

                case WebSocketEventTrigger.TtsSentenceEnded:
                    if (e is TtsEventArgs ttsSentenceEnded)
                        HandleTtsSentenceEnded(ttsSentenceEnded);
                    break;

                case WebSocketEventTrigger.AudioDataReceived:
                    if (e is MessageEventArgs audioData)
                        HandleAudioDataReceived(audioData);
                    break;

                case WebSocketEventTrigger.MusicPlay:
                case WebSocketEventTrigger.MusicPause:
                case WebSocketEventTrigger.MusicStop:
                case WebSocketEventTrigger.MusicLyricUpdate:
                case WebSocketEventTrigger.MusicSeek:
                    if (e is MusicEventArgs musicEvent)
                        HandleMusicEvent(musicEvent);
                    break;

                case WebSocketEventTrigger.SystemStatusUpdate:
                    if (e is SystemStatusEventArgs systemStatus)
                        HandleSystemStatusEvent(systemStatus);
                    break;

                case WebSocketEventTrigger.LlmEmotionUpdate:
                    if (e is LlmEmotionEventArgs llmEmotion)
                        HandleLlmEmotionEvent(llmEmotion);
                    break;

                case WebSocketEventTrigger.McpResponseReceived:
                    if (e is McpEventArgs mcpResponse)
                        HandleMcpResponseReceived(mcpResponse);
                    break;

                case WebSocketEventTrigger.McpError:
                    if (e is McpEventArgs mcpError)
                        HandleMcpError(mcpError);
                    break;

                default:
                    _logger?.LogDebug("Unhandled WebSocket event: {Trigger}", e.Trigger);
                    break;
            }
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Error handling WebSocket event: {Trigger}", e.Trigger);
        }
    }

    #region 分离的事件处理方法

    private void HandleTtsStarted(TtsEventArgs e)
    {
        _audioPlayer?.Reset(); // 重置播放器，准备播放新语音    
        // 只记录日志和触发事件，不切换状态
        // 状态切换由实际的音频数据接收 (HandleAudioDataReceived) 控制
        _logger?.LogInformation("TTS started: {Text}, 当前状态: {State}, 监听模式: {Mode}",
            e.Text, CurrentState, _listeningMode);
        TtsStateChanged?.Invoke(this, e.TtsMessage!);
        // 进入说话状态（Listening 或 Idle 下的 TTS 开始都会切到 Speaking；其他状态下该触发会被忽略并记录）
        _stateMachine?.RequestTransition(ConversationTrigger.TtsStarted, "TTS started");

    }

    private void HandleTtsStopped(TtsEventArgs e)
    {
        // 只记录日志和触发事件，不切换状态
        // 状态切换由音频播放完成事件 (OnAudioPlaybackStopped) 控制
        _logger?.LogInformation("TTS stopped, 当前状态: {State}, 监听模式: {Mode}",
            CurrentState, _listeningMode);
        TtsStateChanged?.Invoke(this, e.TtsMessage!);
        _audioPlayer?.CompleteAdding(); // 标记音频数据添加完成
    }

    private void HandleTtsSentenceStarted(TtsEventArgs e)
    {
        _logger?.LogDebug("TTS句子开始: {Text}", e.Text);
        TtsStateChanged?.Invoke(this, e.TtsMessage!);
    }

    private void HandleTtsSentenceEnded(TtsEventArgs e)
    {
        _logger?.LogDebug("TTS句子结束");
        TtsStateChanged?.Invoke(this, e.TtsMessage!);
    }

    private async void HandleAudioDataReceived(MessageEventArgs e)
    {
        if (e.AudioData == null) return;

        _logger?.LogDebug("收到WebSocket音频数据，长度: {Length}", e.AudioData.Length);

        if (_audioPlayer != null && _audioCodec != null && _config != null)
        {
            // 解码并播放音频数据 - 使用输出采样率
            var pcmData = _audioCodec.Decode(e.AudioData, _config.AudioOutputSampleRate, _config.AudioChannels);
            await _audioPlayer.PlayAsync(pcmData, _config.AudioOutputSampleRate, _config.AudioChannels);
        }
    }

    private void HandleMusicEvent(MusicEventArgs e)
    {
        _logger?.LogDebug("收到音乐消息: {Action}, 歌曲: {Song}", e.Action, e.SongName);
        MusicMessageReceived?.Invoke(this, e.MusicMessage!);
    }

    private void HandleSystemStatusEvent(SystemStatusEventArgs e)
    {
        _logger?.LogDebug("收到系统状态消息: {Component}, 状态: {Status}", e.Component, e.Status);
        SystemStatusMessageReceived?.Invoke(this, e.SystemStatusMessage!);
    }

    private void HandleLlmEmotionEvent(LlmEmotionEventArgs e)
    {
        _logger?.LogDebug("收到LLM情感消息: {Emotion}", e.Emotion);
        LlmMessageReceived?.Invoke(this, e.LlmMessage!);
    }

    private void HandleMcpResponseReceived(McpEventArgs e)
    {
        if (string.IsNullOrEmpty(e.ResponseJson)) return;

        try
        {
            _logger?.LogDebug("收到MCP响应: {Response}", e.ResponseJson);

            // 解析JSON-RPC 2.0响应
            var responseElement = JsonSerializer.Deserialize<JsonDocument>(e.ResponseJson);
            if (responseElement != null)
            {
                // 检查是否是初始化响应
                if (responseElement.RootElement.TryGetProperty("id", out var idElement) &&
                    responseElement.RootElement.TryGetProperty("method", out var methodElement))
                {
                    var method = methodElement.GetString();
                    var requestId = idElement.ValueKind == JsonValueKind.Number && idElement.TryGetInt32(out var numericId)
                        ? numericId
                        : 0;

                    _logger?.LogDebug("处理MCP响应, 方法: {Method}, id: {Id}", method, requestId);

                    responseElement.RootElement.TryGetProperty("params", out var resultElement);
                    switch (method)
                    {
                        case "initialize":
                            // 服务端（MCP client）发来的 initialize 请求，回 result 并记录它下发的识图接口
                            HandleMcpInitializeResponse(resultElement, requestId);
                            break;

                        case "tools/list":
                            // 服务端请求工具列表，按原 id 回复
                            HandleMcpToolsListResponse(resultElement, requestId);
                            break;

                        case "tools/call":
                            // 处理工具调用响应
                            HandleMcpToolCallResponse(e.ResponseJson);
                            break;
                        default:
                            _logger?.LogDebug("收到未知类型的协议消息: {Type}", method);
                            break;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "处理MCP响应时发生错误");
        }
    }

    private void HandleMcpError(McpEventArgs e)
    {
        _logger?.LogError(e.Error, "MCP协议发生错误");
        ErrorOccurred?.Invoke(this, $"MCP错误: {e.Error?.Message}");
    }

    #endregion

    /// <summary>
    /// 处理 MCP 初始化请求：按 MCP 规范回 result（服务端要拿到它才会继续发 tools/list），
    /// 并记录服务端下发的识图接口（<c>capabilities.vision</c>）。
    /// </summary>
    private void HandleMcpInitializeResponse(JsonElement parameters, int requestId)
    {
        try
        {
            _logger?.LogInformation("设备已准备好MCP初始化，开始自动初始化MCP协议");

            TryRaiseVisionCapability(parameters);

            if (_communicationClient is WebSocketClient wsClient)
            {
                // 回复服务端的 initialize 请求；不回 result 的话部分服务端不会继续 tools/list。
                var resultJson = JsonSerializer.Serialize(new
                {
                    jsonrpc = "2.0",
                    id = requestId,
                    result = new
                    {
                        protocolVersion = "2024-11-05",
                        capabilities = new { tools = new { } },
                        serverInfo = new { name = "Verdure.Assistant", version = "1.0.0" }
                    }
                });

                _ = Task.Run(async () =>
                {
                    try
                    {
                        await wsClient.SendMcpMessageAsync(JsonDocument.Parse(resultJson));
                        _logger?.LogInformation("已响应 MCP initialize（id={Id}）", requestId);
                        await wsClient.InitializeMcpAsync();
                        _logger?.LogInformation("MCP协议初始化完成");
                    }
                    catch (Exception ex)
                    {
                        _logger?.LogError(ex, "MCP初始化过程中发生错误");
                    }
                });
            }
            else
            {
                _logger?.LogWarning("无法自动初始化MCP：WebSocketClient或MCP集成服务未设置");
            }
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "MCP自动初始化失败");
            ErrorOccurred?.Invoke(this, $"MCP初始化失败: {ex.Message}");
        }
    }

    /// <summary>
    /// 从 initialize 参数里取服务端下发的识图接口并广播。令牌是会话级的，不写日志。
    /// </summary>
    private void TryRaiseVisionCapability(JsonElement parameters)
    {
        try
        {
            if (parameters.ValueKind != JsonValueKind.Object ||
                !parameters.TryGetProperty("capabilities", out var capabilities) ||
                !capabilities.TryGetProperty("vision", out var vision) ||
                vision.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            var url = vision.TryGetProperty("url", out var urlElement) && urlElement.ValueKind == JsonValueKind.String
                ? urlElement.GetString()
                : null;
            if (string.IsNullOrWhiteSpace(url))
            {
                return;
            }

            var token = vision.TryGetProperty("token", out var tokenElement) && tokenElement.ValueKind == JsonValueKind.String
                ? tokenElement.GetString()
                : null;

            _logger?.LogInformation(
                "服务端下发识图接口 {Url}（令牌{TokenState}）", url, string.IsNullOrWhiteSpace(token) ? "缺失" : "已提供");

            VisionCapabilityReceived?.Invoke(this, new VisionCapabilityEventArgs(url, token));
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "解析服务端下发的识图接口失败");
        }
    }

    /// <summary>
    /// 处理服务端的工具列表请求：按原 id 回复，id 不对服务端会把响应丢掉。
    /// </summary>
    private void HandleMcpToolsListResponse(JsonElement toolsElement, int requestId)
    {
        try
        {
            var tools = new List<SimpleMcpTool>();
            var toolList = _mcpServer.GetTools();

            foreach (var tool in toolList)
            {
                tools.Add(new SimpleMcpTool
                {
                    Name = tool.Name,
                    Description = tool.Description,
                    InputSchema = tool.InputSchema,
                });
            }

            _logger?.LogInformation("响应mcp 工具列表（id={Id}，{Count} 个工具）", requestId, tools.Count);

            if (_communicationClient is WebSocketClient wsClient)
            {
                // 在后台线程执行MCP初始化
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await wsClient.SendMcpToolsListResponseAsync(requestId, tools, null);
                        _logger?.LogInformation("mcp 工具列表已发送");
                    }
                    catch (Exception ex)
                    {
                        _logger?.LogError(ex, "mcp 工具列表发生错误");
                    }
                });
            }
            else
            {
                _logger?.LogWarning("无法自动初始化MCP：WebSocketClient或MCP集成服务未设置");
            }
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "处理MCP工具列表响应失败");
        }
    }

    /// <summary>
    /// 处理MCP工具调用响应
    /// </summary>
    private void HandleMcpToolCallResponse(string resultJson)
    {
        try
        {
            if (_communicationClient is WebSocketClient wsClient)
            {
                // 在后台线程执行MCP初始化
                _ = Task.Run(async () =>
                {
                    try
                    {
                        // 如果有MCP集成服务，注册工具调用结果
                        _logger?.LogInformation("响应mcp 工具调用结果");
                        var content = await _mcpServer.HandleRequestAsync(resultJson);
                        _logger?.LogDebug(
                            "MCP tools/call 回复（{Length} 字节）：{Preview}",
                            content.Length,
                            content.Length > 600 ? content[..600] : content);
                        await wsClient.SendMcpMessageAsync(JsonDocument.Parse(content));
                    }
                    catch (Exception ex)
                    {
                        _logger?.LogError(ex, "mcp 工具列表发生错误");
                    }
                });
            }
            else
            {
                _logger?.LogWarning("处理MCP工具调用响应失败：WebSocketClient或MCP集成服务未设置");
            }
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "处理MCP工具调用响应失败");
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        _initialized = false;

        try
        {
            _logger?.LogInformation("开始释放VoiceChatService资源");

            CancelPendingConnect();
            try { StopAudioSendLoopAsync().GetAwaiter().GetResult(); }
            catch (Exception ex) { _logger?.LogDebug(ex, "停止音频发送循环时出现警告"); }

            // 1. 停止语音聊天状态，但不停止录制
            try
            {
                _isVoiceChatActive = false;
                VoiceChatStateChanged?.Invoke(this, false);
                _logger?.LogDebug("语音聊天状态已停止");
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "停止语音聊天状态时出错");
            }

            // 2. 释放通信客户端
            if (_communicationClient != null)
            {
                try
                {
                    // 如果是WebSocket客户端，取消订阅统一事件
                    if (_communicationClient is WebSocketClient webSocketClient)
                    {
                        webSocketClient.WebSocketEventOccurred -= OnWebSocketEventOccurred;
                    }

                    _communicationClient.Dispose();
                }
                catch (Exception ex)
                {
                    _logger?.LogWarning(ex, "释放通信客户端时出错");
                }
            }

            // 3. 释放音频录制器 - 新逻辑：只在程序最终关闭时停止录制
            if (_audioStreamManager != null)
            {
                try
                {
                    _audioStreamManager.DataAvailable -= OnAudioDataReceived;

                    // 只有在程序完全关闭时才停止录制，这里不停止录制
                    // 录制会在程序退出时由单例的Dispose方法处理
                    _logger?.LogDebug("取消订阅音频数据事件，但保持录制运行");

                    // 不调用 StopRecordingAsync() 和 Dispose()
                    // if (_audioStreamManager is IDisposable disposableRecorder)
                    // {
                    //     disposableRecorder.Dispose();
                    // }
                }
                catch (Exception ex)
                {
                    _logger?.LogWarning(ex, "取消订阅音频录制器时出错");
                }
            }

            // 4. 释放音频播放器
            if (_audioPlayer != null)
            {
                try
                {
                    _audioPlayer.PlaybackStopped -= OnAudioPlaybackStopped;

                    if (_audioPlayer is IDisposable disposablePlayer)
                    {
                        disposablePlayer.Dispose();
                    }
                }
                catch (Exception ex)
                {
                    _logger?.LogWarning(ex, "释放音频播放器时出错");
                }
            }
            // 5. 释放音频编解码器
            if (_audioCodec != null)
            {
                try
                {
                    if (_audioCodec is IDisposable disposableCodec)
                    {
                        disposableCodec.Dispose();
                    }
                }
                catch (Exception ex)
                {
                    _logger?.LogWarning(ex, "释放音频编解码器时出错");
                }
            }

            // 6. 释放关键词检测服务
            if (_keywordSpottingService != null)
            {
                try
                {
                    _keywordSpottingService.KeywordDetected -= OnKeywordDetected;
                    _keywordSpottingService.ErrorOccurred -= OnKeywordDetectionError;
                    _keywordSpottingService.Dispose();
                    // _keywordSpottingService = null;  // 修复编译错误：不能赋值null给非可空引用类型
                    _keywordDetectionEnabled = false;
                }
                catch (Exception ex)
                {
                    _logger?.LogWarning(ex, "释放关键词检测服务时出错");
                }
            }

            // 8. 释放中断服务和中断源（替换增强的打断管理器）
            if (_interruptService != null)
            {
                try
                {
                    _interruptService.InterruptOccurred -= OnInterruptOccurred;
                    _interruptService.Dispose();
                }
                catch (Exception ex)
                {
                    _logger?.LogWarning(ex, "释放中断服务时出错");
                }
            }

            // 10. 释放状态机
            if (_stateMachineContext != null)
            {
                try
                {
                    _stateMachineContext.Dispose();
                    _stateMachineContext = null;
                }
                catch (Exception ex)
                {
                    _logger?.LogWarning(ex, "释放状态机上下文时出错");
                }
            }

            if (_stateMachine != null)
            {
                try
                {
                    _stateMachine.StateChanged -= OnStateMachineStateChanged;
                    _stateMachine = null;
                }
                catch (Exception ex)
                {
                    _logger?.LogWarning(ex, "释放状态机时出错");
                }
            }

            // 10. 重置状态
            _isVoiceChatActive = false;

            _logger?.LogInformation("VoiceChatService资源释放完成 - 音频录制保持运行直到程序退出");
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "释放VoiceChatService资源时发生严重错误");
        }
    }

    /// <summary>
    /// 音频流异常恢复机制
    /// 树莓派优化版本：更激进的清理和平台自适应恢复
    /// </summary>
    public async Task<bool> RecoverFromAudioStreamErrorAsync(Exception audioException)
    {
        try
        {
            _logger?.LogWarning(audioException, "检测到音频流异常，开始恢复程序...");

            // 1. 立即停止所有音频操作
            _isVoiceChatActive = false;
            VoiceChatStateChanged?.Invoke(this, false);

            // 2. 强制清理音频流（更激进的清理策略）
            try
            {
                _audioStreamManager?.ForceCleanup();

                // 强制垃圾回收清理悬挂对象
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();

                _logger?.LogInformation("音频系统已强制清理");
            }
            catch (Exception cleanupEx)
            {
                _logger?.LogWarning(cleanupEx, "强制清理音频流时出错");
            }

            // 3. 重置状态机到空闲状态
            try
            {
                _stateMachine?.RequestTransition(ConversationTrigger.ForceIdle, "音频流异常恢复");
                _logger?.LogInformation("状态机已重置到空闲状态");
            }
            catch (Exception stateEx)
            {
                _logger?.LogWarning(stateEx, "重置状态机时出错");
            }

            // 4. 平台自适应等待时间：ARM设备需要更多时间
            var waitTime = Environment.ProcessorCount <= 4 ? 3000 : 2000;
            _logger?.LogDebug("等待系统稳定，等待时间: {WaitTime}ms", waitTime);
            await Task.Delay(waitTime);

            // 5. 尝试重新初始化音频系统
            if (_config?.EnableVoice == true && _audioStreamManager != null)
            {
                try
                {
                    _logger?.LogInformation("尝试重新初始化音频系统...");

                    // 测试性启动和停止，验证音频系统可用性
                    await _audioStreamManager.StartRecordingAsync(_config.AudioSampleRate, _config.AudioChannels);
                    await Task.Delay(500); // 短暂延迟确保启动稳定
                    await _audioStreamManager.StopRecordingAsync();

                    _logger?.LogInformation("音频系统重新初始化成功");
                    return true;
                }
                catch (Exception reinitEx)
                {
                    _logger?.LogError(reinitEx, "重新初始化音频系统失败");
                    return false;
                }
            }

            return true;
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "音频流异常恢复过程失败");
            return false;
        }
    }
}
