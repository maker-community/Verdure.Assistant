using Verdure.Assistant.Bumi;
using Verdure.Assistant.Core.Interfaces;
using Verdure.Assistant.Core.Services;
using Verdure.Assistant.Core.Services.MCP;

var builder = WebApplication.CreateBuilder(args);

// 作为 systemd 服务运行：向 systemd 报告就绪、把日志写进 journal。
builder.Host.UseSystemd();

builder.Services.AddControllers();

builder.Services.AddSingleton<IConfigurationService, ConfigurationService>();
builder.Services.AddSingleton<IKeywordSpottingService, KeywordSpottingService>();
builder.Services.AddSingleton<McpServer>();

// 音频设备就是这台机器人的麦克风和喇叭，不是运行本程序的电脑的声卡。
builder.Services.AddBumiAudio(options => builder.Configuration.GetSection("Bumi").Bind(options));

// 机器人能力：拍照识图（self.camera.*）与运动（self.robot.*）。运动默认关闭，见 appsettings.json。
builder.Services.Configure<BumiCameraOptions>(builder.Configuration.GetSection("BumiCamera"));
builder.Services.Configure<BumiMotionOptions>(builder.Configuration.GetSection("BumiMotion"));
builder.Services.AddSingleton<IImageCaptureService, BumiCameraCaptureService>();
builder.Services.AddSingleton<BumiMotionService>();
builder.Services.AddHostedService<BumiMotionWarmUpService>();
builder.Services.AddHostedService<BumiToolRegistrationService>();
builder.Services.AddSingleton<GamepadTeleopService>();
builder.Services.AddHostedService(provider => provider.GetRequiredService<GamepadTeleopService>());

builder.Services.AddSingleton<IVoiceChatService, VoiceChatService>();
builder.Services.AddHostedService<BumiVoiceChatBootstrapService>();
builder.Services.AddHostedService<BumiWakeWordBridge>();

var app = builder.Build();

app.MapGet("/", () => Results.Ok(new
{
    Service = "Verdure.Assistant.Bumi",
    Description = "机器人语音对话接口",
    Endpoints = new[]
    {
        "GET  /api/voicechat/status",
        "POST /api/voicechat/initialize",
        "POST /api/voicechat/start",
        "POST /api/voicechat/stop",
        "POST /api/voicechat/toggle",
        "POST /api/voicechat/send-text",
        "POST /api/voicechat/interrupt",
        "POST /api/voicechat/auto-mode",
        "POST /api/voicechat/disconnect",
        "GET  /api/robot/status",
        "GET  /api/robot/gamepad",
        "GET  /api/robot/camera/snapshot",
        "POST /api/robot/move",
        "POST /api/robot/stop"
    }
}));

// 机器人能力：状态、手动测试行走、立即停车。语音/手柄最终都落到同一个 BumiMotionService。
app.MapGet("/api/robot/status", (BumiMotionService motion, IImageCaptureService? capture) => Results.Ok(new
{
    motion = motion.Status,
    camera = capture is BumiCameraCaptureService camera
        ? new { enabled = camera.IsSupported(ImageCaptureSource.Camera), frames = camera.FramesReceived }
        : null
}));

app.MapPost("/api/robot/move", async (RobotMoveRequest request, BumiMotionService motion, CancellationToken cancellationToken) =>
{
    if (!RobotMotionCommand.TryParseDirection(request.Direction, out var x, out var y, out var z))
    {
        return Results.BadRequest(new { error = $"未知方向：{request.Direction}" });
    }

    var seconds = Math.Clamp(request.Seconds ?? 1, 1, 3);
    var speed = Math.Clamp(request.SpeedPercent ?? 50, 1, 100) / 100.0;
    var outcome = await motion.MoveAsync(x * speed, y * speed, z * speed, TimeSpan.FromSeconds(seconds), cancellationToken);
    return outcome.Success
        ? Results.Ok(new { message = outcome.Message })
        : Results.Json(new { error = outcome.Message }, statusCode: 409);
});

app.MapPost("/api/robot/stop", (BumiMotionService motion) =>
{
    motion.Stop("HTTP 请求");
    return Results.Ok(new { message = "已停止。" });
});

app.MapGet("/api/robot/gamepad", (GamepadTeleopService gamepad) => Results.Ok(gamepad.Snapshot));

// 诊断用：直接取一张当前画面（JPEG）。不经过大模型，方便确认摄像头通路是否正常。
app.MapGet("/api/robot/camera/snapshot", async (IImageCaptureService? capture, CancellationToken cancellationToken) =>
{
    if (capture is not BumiCameraCaptureService camera)
    {
        return Results.NotFound(new { error = "摄像头未启用" });
    }

    try
    {
        var image = await camera.CaptureAsync(ImageCaptureSource.Camera, cancellationToken);
        return Results.File(image.Data, image.MimeType);
    }
    catch (ImageCaptureException ex)
    {
        return Results.Json(new { error = ex.Message }, statusCode: 503);
    }
});

app.MapControllers();

app.Run();

/// <summary><c>POST /api/robot/move</c> 的请求体。</summary>
internal sealed record RobotMoveRequest(string Direction, int? Seconds, int? SpeedPercent);
