#if FFMPEG_INTEROP_SUPPORTED
using FFmpegInteropX;
#endif
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using BiliBili.UWP.Modules.Playback;
using Windows.Media.Playback;

namespace BiliBili.UWP.Helper
{
    public sealed class FFmpegDashSource : IDisposable
    {
        public PlaybackNetworkStatistics NetworkStatistics { get; }

#if FFMPEG_INTEROP_SUPPORTED
        private static readonly SemaphoreSlim createLock = new SemaphoreSlim(1, 1);
        private static readonly HttpClient streamClient = new HttpClient(new HttpClientHandler
        {
            AutomaticDecompression = DecompressionMethods.None,
            UseCookies = false
        }) { Timeout = System.Threading.Timeout.InfiniteTimeSpan };
        private FFmpegMediaSource videoSource;
        private FFmpegMediaSource audioSource;
        private PlaybackHttpStream videoInput;
        private PlaybackHttpStream audioInput;

        private sealed class FFmpegLogProvider : ILogProvider
        {
            private readonly List<string> messages;

            public FFmpegLogProvider(List<string> messages)
            {
                this.messages = messages;
            }

            public void Log(LogLevel level, string message)
            {
                if (string.IsNullOrWhiteSpace(message))
                {
                    return;
                }

                lock (messages)
                {
                    if (messages.Count == 20) messages.RemoveAt(0);
                    messages.Add(RedactQueryString(message));
                }
            }
        }

        private FFmpegDashSource(FFmpegMediaSource videoSource, FFmpegMediaSource audioSource,
            PlaybackHttpStream videoInput, PlaybackHttpStream audioInput, PlaybackNetworkStatistics statistics)
        {
            this.videoSource = videoSource;
            this.audioSource = audioSource;
            this.videoInput = videoInput;
            this.audioInput = audioInput;
            // 不把仅一个音视频源的下载量当作总活动量。
            NetworkStatistics = videoInput != null && (audioSource == null || audioInput != null) ? statistics : null;
        }
#endif

        public static async Task<FFmpegDashSource> CreateAsync(string videoUrl, string audioUrl,
            bool forceSoftwareDecode = true, string referer = "https://www.bilibili.com",
            string userAgent = "Mozilla/5.0 (Windows NT 10.0; WOW64) AppleWebKit/537.36 Chrome/69.0.3497.100 Safari/537.36",
            bool isLive = false)
        {
#if FFMPEG_INTEROP_SUPPORTED
            if (!IsHttpUrl(videoUrl))
            {
                throw new ArgumentException("DASH video URL must be an absolute HTTP(S) URL.", nameof(videoUrl));
            }
            //无音轨投稿不给音频地址，此时只建视频源
            bool withAudio = !string.IsNullOrWhiteSpace(audioUrl);
            if (withAudio && !IsHttpUrl(audioUrl))
            {
                throw new ArgumentException("DASH audio URL must be an absolute HTTP(S) URL.", nameof(audioUrl));
            }

            var nativeLogs = new List<string>();
            var logProvider = new FFmpegLogProvider(nativeLogs);
            bool logProviderSet = false;
            FFmpegMediaSource createdVideoSource = null;
            FFmpegMediaSource createdAudioSource = null;
            PlaybackHttpStream createdVideoInput = null;
            PlaybackHttpStream createdAudioInput = null;
            var statistics = isLive ? null : new PlaybackNetworkStatistics(videoUrl, audioUrl);
            string stage = "初始化播放源";
            // FFmpegInteropX 日志设置为进程级全局状态,并发创建会互相摘掉对方的日志提供器,
            // 用锁串行化"日志设置+源创建",确保原生日志可追溯
            await createLock.WaitAsync();
            try
            {
                var config = new MediaSourceConfig();
                if (forceSoftwareDecode)
                {
                    config.Video.VideoDecoderMode = VideoDecoderMode.ForceFFmpegSoftwareDecoder;
                }
                else
                {
                    config.Video.VideoDecoderMode = VideoDecoderMode.Automatic;
                }
                config.FFmpegOptions["referer"] = referer ?? "https://www.bilibili.com";
                config.FFmpegOptions["user_agent"] = userAgent ?? "Mozilla/5.0";
                config.FFmpegOptions["reconnect"] = 1;
                config.FFmpegOptions["reconnect_streamed"] = 1;
                config.FFmpegOptions["reconnect_on_network_error"] = 1;
                if (isLive)
                {
                    // 单条线路的网络等待必须有界，才能尝试其他 CDN 或 HLS 源。
                    config.FFmpegOptions["rw_timeout"] = 10000000L;
                    config.FFmpegOptions["reconnect_max_retries"] = 1;
                    config.FFmpegOptions["reconnect_delay_max"] = 2;
                }

                FFmpegInteropLogging.SetLogLevel(LogLevel.Warning);
                FFmpegInteropLogging.SetLogProvider(logProvider);
                logProviderSet = true;
                stage = isLive ? "打开直播源" : "打开视频源";
                if (!isLive)
                    createdVideoInput = await OpenNetworkInputAsync(videoUrl, referer, userAgent, statistics, false);
                if (createdVideoInput != null)
                {
                    try
                    {
                        createdVideoSource = await FFmpegMediaSource.CreateFromStreamAsync(createdVideoInput.AsRandomAccessStream(), config);
                    }
                    catch (Exception)
                    {
                        // 自定义输入探测失败时保留原生拉流的格式兼容性。
                        createdVideoInput.Dispose();
                        createdVideoInput = null;
                    }
                }
                if (createdVideoSource == null)
                {
                    createdVideoInput?.Dispose();
                    createdVideoInput = null;
                    createdVideoSource = await FFmpegMediaSource.CreateFromUriAsync(videoUrl, config);
                }
                if (createdVideoSource == null)
                {
                    throw new InvalidOperationException("无法创建视频播放源");
                }
                if (!withAudio)
                {
                    return new FFmpegDashSource(createdVideoSource, null, createdVideoInput, null, statistics);
                }
                stage = "打开音频源";
                if (!isLive)
                    createdAudioInput = await OpenNetworkInputAsync(audioUrl, referer, userAgent, statistics, true);
                if (createdAudioInput != null)
                {
                    try
                    {
                        createdAudioSource = await FFmpegMediaSource.CreateFromStreamAsync(createdAudioInput.AsRandomAccessStream(), config);
                    }
                    catch (Exception)
                    {
                        createdAudioInput.Dispose();
                        createdAudioInput = null;
                    }
                }
                if (createdAudioSource == null)
                {
                    createdAudioInput?.Dispose();
                    createdAudioInput = null;
                    createdAudioSource = await FFmpegMediaSource.CreateFromUriAsync(audioUrl, config);
                }
                if (createdAudioSource == null)
                {
                    throw new InvalidOperationException("无法创建音频播放源");
                }
                return new FFmpegDashSource(createdVideoSource, createdAudioSource,
                    createdVideoInput, createdAudioInput, statistics);
            }
            catch (Exception ex)
            {
                string nativeLog;
                lock (nativeLogs)
                {
                    nativeLog = string.Join(" | ", nativeLogs);
                }
                LogHelper.WriteLog(
                    "FFmpeg 播放源原生日志（" + stage + "，HRESULT=0x" + ex.HResult.ToString("X8") + "）: " +
                    (string.IsNullOrWhiteSpace(nativeLog) ? "<empty>" : nativeLog),
                    LogType.ERROR);
                DisposeSources(createdVideoSource, createdAudioSource, createdVideoInput, createdAudioInput);
                throw new SourceException(stage + "失败（HRESULT=0x" + ex.HResult.ToString("X8") + "）\r\n"
                    + RedactQueryString(ex.Message) + (string.IsNullOrWhiteSpace(nativeLog) ? string.Empty : "\r\n" + nativeLog), ex);
            }
            finally
            {
                if (logProviderSet)
                {
                    FFmpegInteropLogging.SetDefaultLogProvider();
                }
                createLock.Release();
            }
#else
            return await Task.FromResult<FFmpegDashSource>(null);
#endif
        }

#if FFMPEG_INTEROP_SUPPORTED
        private static async Task<PlaybackHttpStream> OpenNetworkInputAsync(string url, string referer,
            string userAgent, PlaybackNetworkStatistics statistics, bool isAudio)
        {
            var path = new Uri(url).AbsolutePath;
            if (path.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase)
                || path.EndsWith(".m3u", StringComparison.OrdinalIgnoreCase)
                || path.EndsWith(".mpd", StringComparison.OrdinalIgnoreCase)) return null;

            PlaybackHttpStream input = null;
            try
            {
                input = await PlaybackHttpStream.OpenAsync(streamClient, url,
                    referer ?? "https://www.bilibili.com", userAgent ?? "Mozilla/5.0",
                    (responseUrl, bytes) => statistics.RecordDownload(isAudio, responseUrl, bytes));
                var contentType = input.ContentType ?? string.Empty;
                if (contentType.IndexOf("mpegurl", StringComparison.OrdinalIgnoreCase) < 0
                    && contentType.IndexOf("dash+xml", StringComparison.OrdinalIgnoreCase) < 0)
                    return input;
            }
            catch (Exception ex) when (ex is NotSupportedException || ex is InvalidDataException
                || ex is IOException || ex is HttpRequestException || ex is OperationCanceledException)
            {
                // 无法可靠定位的源继续走原生 HTTP；统计不可用不应阻止播放。
            }
            input?.Dispose();
            return null;
        }

        private static void DisposeSources(FFmpegMediaSource video, FFmpegMediaSource audio,
            PlaybackHttpStream videoStream, PlaybackHttpStream audioStream)
        {
            // 原生 Close 会等待读取线程，先取消托管 HTTP，避免等待网络超时。
            videoStream?.CancelPendingReads();
            audioStream?.CancelPendingReads();
            try
            {
                try { audio?.Dispose(); }
                finally { video?.Dispose(); }
            }
            finally
            {
                try { audioStream?.Dispose(); }
                finally { videoStream?.Dispose(); }
            }
        }

        private static bool IsHttpUrl(string value)
        {
            return Uri.TryCreate(value, UriKind.Absolute, out var uri)
                && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
        }

        private sealed class SourceException : Exception
        {
            public SourceException(string message, Exception inner) : base(message, inner)
            {
                HResult = inner.HResult;
            }
        }
#endif

        internal static string RedactQueryString(string message)
        {
            var queryIndex = message.IndexOf('?');
            return queryIndex < 0
                ? message.Trim()
                : message.Substring(0, queryIndex + 1).Trim() + "<redacted>";
        }

        public string VideoDecoderDescription
        {
            get
            {
#if FFMPEG_INTEROP_SUPPORTED
                var stream = videoSource?.CurrentVideoStream;
                if (stream == null) return "未就绪";
                switch (stream.DecoderEngine)
                {
                    case DecoderEngine.FFmpegD3D11HardwareDecoder: return "FFmpeg D3D11 硬件解码";
                    case DecoderEngine.FFmpegSoftwareDecoder: return "FFmpeg 软件解码";
                    case DecoderEngine.SystemDecoder: return "系统解码器";
                    default: return "未知";
                }
#else
                return "当前架构不支持";
#endif
            }
        }

        public MediaPlaybackItem CreateVideoPlaybackItem()
        {
#if FFMPEG_INTEROP_SUPPORTED
            return videoSource?.CreateMediaPlaybackItem();
#else
            return null;
#endif
        }

        public MediaPlaybackItem CreateAudioPlaybackItem()
        {
#if FFMPEG_INTEROP_SUPPORTED
            return audioSource?.CreateMediaPlaybackItem();
#else
            return null;
#endif
        }

        public void CancelPendingReads()
        {
#if FFMPEG_INTEROP_SUPPORTED
            videoInput?.CancelPendingReads();
            audioInput?.CancelPendingReads();
#endif
        }

        public void Dispose()
        {
#if FFMPEG_INTEROP_SUPPORTED
            var oldVideoSource = videoSource;
            var oldAudioSource = audioSource;
            var oldVideoInput = videoInput;
            var oldAudioInput = audioInput;
            videoSource = null;
            audioSource = null;
            videoInput = null;
            audioInput = null;
            DisposeSources(oldVideoSource, oldAudioSource, oldVideoInput, oldAudioInput);
#endif
        }
    }
}
