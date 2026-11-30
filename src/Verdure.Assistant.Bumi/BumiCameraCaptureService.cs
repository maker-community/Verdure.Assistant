using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Noetix.Sdk.Bumi;
using SkiaSharp;
using Verdure.Assistant.Core.Interfaces;

namespace Verdure.Assistant.Bumi;

/// <summary>
/// 用机器人摄像头实现 <see cref="IImageCaptureService"/>：订阅脱敏视频流，把一帧 YUYV422 转成 JPEG。
/// </summary>
/// <remarks>
/// 两个必须知道的限制（见 docs/verification.md）：
/// <list type="bullet">
/// <item>EDU 算力板机型上 <c>SubscribeInternalVideoCapture</c> 是 0 帧，能用的只有脱敏流
/// <c>SubscribeInternalVideoDesensed</c>；它的人脸已经打码，所以能做识图、不能做人脸识别。</item>
/// <item>回调里的 <see cref="VideoStream.VideoData"/> 只在回调期间有效，必须复制；
/// 为了不让 30 fps × 600 KB 的拷贝白烧 CPU，只有正在拍照时才复制。</item>
/// </list>
/// </remarks>
public sealed class BumiCameraCaptureService : IImageCaptureService, IDisposable
{
    private readonly BumiMediaSession _media;
    private readonly BumiCameraOptions _options;
    private readonly ILogger<BumiCameraCaptureService> _logger;
    private readonly SemaphoreSlim _captureGate = new(1, 1);
    private readonly object _gate = new();

    private TaskCompletionSource<VideoFrame>? _pending;
    private bool _subscribed;
    private bool _disposed;
    private long _framesReceived;

    public BumiCameraCaptureService(
        BumiMediaSession media,
        IOptions<BumiCameraOptions> options,
        ILogger<BumiCameraCaptureService> logger)
    {
        _media = media;
        _options = options.Value;
        _logger = logger;
    }

    /// <summary>已收到的帧数，用于状态接口判断摄像头是否真的有画面。</summary>
    public long FramesReceived => Interlocked.Read(ref _framesReceived);

    public bool IsSupported(ImageCaptureSource source) => source == ImageCaptureSource.Camera && _options.Enabled;

    public async Task<CapturedImage> CaptureAsync(ImageCaptureSource source, CancellationToken cancellationToken = default)
    {
        if (source != ImageCaptureSource.Camera)
        {
            throw new ImageCaptureException("机器人只有摄像头，不支持截取屏幕");
        }

        if (!_options.Enabled)
        {
            throw new ImageCaptureException("摄像头已在配置中关闭（BumiCamera.Enabled=false）");
        }

        await _captureGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            EnsureSubscribed();

            var pending = new TaskCompletionSource<VideoFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                _pending = pending;
            }

            VideoFrame frame;
            var timeout = TimeSpan.FromMilliseconds(Math.Clamp(_options.FrameTimeoutMs, 500, 15000));
            try
            {
                frame = await pending.Task.WaitAsync(timeout, cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                throw new ImageCaptureException(
                    $"摄像头 {timeout.TotalSeconds:0.#} 秒内没有画面。确认机器人已开机、" +
                    "noetix-video-capture 服务在运行，且 DDS 可达。");
            }
            finally
            {
                lock (_gate)
                {
                    _pending = null;
                }
            }

            return Encode(frame);
        }
        finally
        {
            _captureGate.Release();
        }
    }

    private void EnsureSubscribed()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_subscribed)
            {
                return;
            }

            try
            {
                _media.Media.SubscribeInternalVideoDesensed(OnVideoFrame);
                _subscribed = true;
                _logger.LogInformation("已订阅摄像头脱敏视频流，等待第一帧");
            }
            catch (Exception ex)
            {
                throw new ImageCaptureException($"订阅摄像头失败：{ex.Message}", ex);
            }
        }
    }

    /// <summary>SDK 线程回调：立刻返回，只在有人等图时复制一帧。</summary>
    private void OnVideoFrame(in VideoStream stream)
    {
        TaskCompletionSource<VideoFrame>? pending;
        lock (_gate)
        {
            pending = _pending;
        }

        if (pending is null)
        {
            return;
        }

        try
        {
            var width = (int)stream.Width;
            var height = (int)stream.Height;
            var expected = YuyvConverter.GetExpectedLength(width, height);
            if (width <= 0 || height <= 0 || stream.VideoData.Length < expected)
            {
                pending.TrySetException(new ImageCaptureException(
                    $"摄像头帧格式不符：{width}x{height}，{stream.VideoData.Length} 字节（期望 YUYV422 {expected} 字节）"));
                return;
            }

            var data = stream.VideoData[..expected].ToArray();
            Interlocked.Increment(ref _framesReceived);
            pending.TrySetResult(new VideoFrame(data, width, height));
        }
        catch (Exception ex)
        {
            // 绝不能把异常抛回原生线程。
            pending.TrySetException(ex);
            _logger.LogWarning(ex, "处理摄像头帧失败");
        }
    }

    private CapturedImage Encode(VideoFrame frame)
    {
        var bgra = new byte[frame.Width * frame.Height * 4];
        YuyvConverter.ToBgra(frame.Data, frame.Width, frame.Height, bgra);

        var quality = Math.Clamp(_options.JpegQuality, 1, 100);
        var info = new SKImageInfo(frame.Width, frame.Height, SKColorType.Bgra8888, SKAlphaType.Opaque);
        var handle = GCHandle.Alloc(bgra, GCHandleType.Pinned);
        try
        {
            using var bitmap = new SKBitmap();
            if (!bitmap.InstallPixels(info, handle.AddrOfPinnedObject(), frame.Width * 4))
            {
                throw new ImageCaptureException("创建位图失败");
            }

            using var image = SKImage.FromBitmap(bitmap);
            using var encoded = image.Encode(SKEncodedImageFormat.Jpeg, quality)
                ?? throw new ImageCaptureException("JPEG 编码失败");

            var bytes = encoded.ToArray();
            _logger.LogInformation(
                "拍照完成：{Width}x{Height}，{Kb} KB JPEG（累计 {Frames} 帧）",
                frame.Width, frame.Height, bytes.Length / 1024, FramesReceived);
            return new CapturedImage(bytes, "image/jpeg", frame.Width, frame.Height);
        }
        finally
        {
            handle.Free();
        }
    }

    public void Dispose()
    {
        TaskCompletionSource<VideoFrame>? pending;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            pending = _pending;
            _pending = null;
        }

        pending?.TrySetException(new ImageCaptureException("服务正在退出，拍照已取消"));

        if (_subscribed)
        {
            try
            {
                _media.Media.SubscribeInternalVideoDesensed(null);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "取消订阅摄像头失败");
            }

            _subscribed = false;
        }

        _captureGate.Dispose();
    }

    private readonly record struct VideoFrame(byte[] Data, int Width, int Height);
}
