using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;

namespace BiliBili.UWP.Modules.Playback
{
    // 只缓存 HTTP 自身的读取缓冲；定位时通过 Range 重新打开响应，不把整段媒体放入内存。
    public sealed class PlaybackHttpStream : Stream
    {
        private const int MaximumReadRetries = 2;
        private static readonly TimeSpan OperationTimeout = TimeSpan.FromSeconds(15);
        private readonly HttpClient client;
        private readonly Uri uri;
        private readonly string referer;
        private readonly string userAgent;
        private readonly Action<string, ulong> recordDownload;
        private readonly SemaphoreSlim operations = new SemaphoreSlim(1, 1);
        private readonly object cancellationSync = new object();
        private readonly CancellationTokenSource lifetime = new CancellationTokenSource();
        private readonly CancellationToken lifetimeToken;
        private HttpResponseMessage response;
        private Stream responseStream;
        private string responseUrl;
        private long length = -1;
        private long position;
        private int disposed;
        private bool cancellationDisposed;

        private PlaybackHttpStream(HttpClient client, Uri uri, string referer, string userAgent,
            Action<string, ulong> recordDownload)
        {
            this.client = client;
            this.uri = uri;
            this.referer = referer;
            this.userAgent = userAgent;
            this.recordDownload = recordDownload;
            lifetimeToken = lifetime.Token;
        }

        public static async Task<PlaybackHttpStream> OpenAsync(HttpClient client, string url,
            string referer, string userAgent, Action<string, ulong> recordDownload,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            if (client == null) throw new ArgumentNullException(nameof(client));
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)
                || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
                throw new ArgumentException("The media URL must be an absolute HTTP(S) URL.", nameof(url));

            var stream = new PlaybackHttpStream(client, uri, referer, userAgent, recordDownload);
            try
            {
                await stream.OpenResponseAsync(cancellationToken).ConfigureAwait(false);
                return stream;
            }
            catch
            {
                stream.Dispose();
                throw;
            }
        }

        public string ContentType { get; private set; }
        public override bool CanRead => Volatile.Read(ref disposed) == 0;
        public override bool CanSeek => Volatile.Read(ref disposed) == 0;
        public override bool CanWrite => false;
        public override long Length { get { ThrowIfDisposed(); return length; } }
        public override long Position
        {
            get { ThrowIfDisposed(); return Interlocked.Read(ref position); }
            set { Seek(value, SeekOrigin.Begin); }
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            return ReadAsync(buffer, offset, count, CancellationToken.None).GetAwaiter().GetResult();
        }

        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count,
            CancellationToken cancellationToken)
        {
            if (buffer == null) throw new ArgumentNullException(nameof(buffer));
            if (offset < 0) throw new ArgumentOutOfRangeException(nameof(offset));
            if (count < 0) throw new ArgumentOutOfRangeException(nameof(count));
            if (offset > buffer.Length - count) throw new ArgumentException("The buffer range is invalid.");
            ThrowIfDisposed();

            using (var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lifetimeToken))
            {
                await operations.WaitAsync(linked.Token).ConfigureAwait(false);
                try
                {
                    ThrowIfDisposed();
                    linked.Token.ThrowIfCancellationRequested();
                    if (count == 0 || position >= length) return 0;
                    var requested = (int)Math.Min(count, length - position);
                    int read;
                    int retries = 0;
                    while (true)
                    {
                        linked.Token.ThrowIfCancellationRequested();
                        try
                        {
                            if (responseStream == null)
                                await OpenResponseAsync(linked.Token).ConfigureAwait(false);
                            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(linked.Token))
                            {
                                timeout.CancelAfter(OperationTimeout);
                                // 部分底层流不响应 ReadAsync 的 token，关闭响应也能中断其读取。
                                var currentResponse = response;
                                using (timeout.Token.Register(() => currentResponse.Dispose()))
                                    read = await responseStream.ReadAsync(buffer, offset, requested, timeout.Token)
                                        .ConfigureAwait(false);
                            }
                            if (read == 0) throw new IOException("The media response ended before its declared length.");
                            break;
                        }
                        catch (Exception ex) when (CanRetry(ex, linked.Token, retries))
                        {
                            retries++;
                            CloseResponse();
                        }
                        catch
                        {
                            CloseResponse();
                            linked.Token.ThrowIfCancellationRequested();
                            throw;
                        }
                    }

                    Interlocked.Add(ref position, read);
                    // 媒体探测、重新定位后重复收到的字节也计入本次播放源的活动量。
                    recordDownload?.Invoke(responseUrl, (ulong)read);
                    return read;
                }
                finally
                {
                    operations.Release();
                }
            }
        }

        private static bool CanRetry(Exception exception, CancellationToken token, int retries)
        {
            return !token.IsCancellationRequested && retries < MaximumReadRetries
                && !(exception is InvalidDataException)
                && (exception is IOException || exception is HttpRequestException
                    || exception is OperationCanceledException || exception is ObjectDisposedException);
        }

        private async Task OpenResponseAsync(CancellationToken cancellationToken)
        {
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lifetimeToken))
            using (var request = new HttpRequestMessage(HttpMethod.Get, uri))
            {
                timeout.CancelAfter(OperationTimeout);
                request.Headers.Range = new RangeHeaderValue(position, null);
                request.Headers.TryAddWithoutValidation("Accept-Encoding", "identity");
                if (!string.IsNullOrWhiteSpace(referer))
                    request.Headers.TryAddWithoutValidation("Referer", referer);
                if (!string.IsNullOrWhiteSpace(userAgent))
                    request.Headers.TryAddWithoutValidation("User-Agent", userAgent);

                var opened = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                    .ConfigureAwait(false);
                try
                {
                    opened.EnsureSuccessStatusCode();
                    if (opened.Content == null)
                        throw new InvalidDataException("The media response does not contain a body.");
                    foreach (var encoding in opened.Content.Headers.ContentEncoding)
                        if (!string.Equals(encoding, "identity", StringComparison.OrdinalIgnoreCase))
                            throw new InvalidDataException("The media response must not use content encoding.");
                    long responseLength;
                    if (opened.StatusCode == HttpStatusCode.PartialContent)
                    {
                        var range = opened.Content.Headers.ContentRange;
                        if (range == null || !string.Equals(range.Unit, "bytes", StringComparison.OrdinalIgnoreCase)
                            || range.From != position || !range.To.HasValue || range.To < range.From)
                            throw new InvalidDataException("The media response returned an invalid byte range.");
                        if (!range.Length.HasValue)
                            throw new NotSupportedException("The media response does not provide its total length.");
                        if (range.To >= range.Length
                            || (opened.Content.Headers.ContentLength.HasValue
                                && opened.Content.Headers.ContentLength != range.To - range.From + 1))
                            throw new InvalidDataException("The media response returned an inconsistent byte range.");
                        responseLength = range.Length.Value;
                    }
                    else if (opened.StatusCode == HttpStatusCode.OK && position == 0)
                    {
                        // 0- 请求也必须证明支持 Range，否则探测尾部或拖动后才会暴露不可定位。
                        throw new NotSupportedException("The media server does not support byte ranges.");
                    }
                    else
                    {
                        throw new InvalidDataException("The media server did not honor the requested byte range.");
                    }

                    if (length >= 0 && responseLength != length)
                        throw new InvalidDataException("The media length changed while reading.");
                    using (timeout.Token.Register(() => opened.Dispose()))
                    {
                        var input = await opened.Content.ReadAsStreamAsync().ConfigureAwait(false);
                        timeout.Token.ThrowIfCancellationRequested();
                        length = responseLength;
                        ContentType = opened.Content.Headers.ContentType?.MediaType;
                        responseUrl = opened.RequestMessage?.RequestUri?.AbsoluteUri ?? uri.AbsoluteUri;
                        responseStream = input;
                        response = opened;
                    }
                }
                catch
                {
                    opened.Dispose();
                    throw;
                }
            }
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            ThrowIfDisposed();
            operations.Wait();
            try
            {
                ThrowIfDisposed();
                long target;
                switch (origin)
                {
                    case SeekOrigin.Begin: target = offset; break;
                    case SeekOrigin.Current: target = checked(position + offset); break;
                    case SeekOrigin.End: target = checked(length + offset); break;
                    default: throw new ArgumentOutOfRangeException(nameof(origin));
                }
                if (target < 0) throw new IOException("Cannot seek before the beginning of the media stream.");
                if (target != position)
                {
                    CloseResponse();
                    Interlocked.Exchange(ref position, target);
                }
                return position;
            }
            finally
            {
                operations.Release();
            }
        }

        public void CancelPendingReads()
        {
            lock (cancellationSync)
            {
                if (!cancellationDisposed) lifetime.Cancel();
            }
        }

        private void ThrowIfDisposed()
        {
            if (Volatile.Read(ref disposed) != 0) throw new ObjectDisposedException(nameof(PlaybackHttpStream));
        }

        private void CloseResponse()
        {
            var oldResponse = response;
            response = null;
            responseStream = null;
            oldResponse?.Dispose();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && Interlocked.CompareExchange(ref disposed, 1, 0) == 0)
            {
                CancelPendingReads();
                operations.Wait();
                try
                {
                    CloseResponse();
                    lock (cancellationSync)
                    {
                        lifetime.Dispose();
                        cancellationDisposed = true;
                    }
                }
                finally
                {
                    operations.Release();
                }
            }
            base.Dispose(disposing);
        }

        public override void Flush() { ThrowIfDisposed(); }
        public override void SetLength(long value) { throw new NotSupportedException(); }
        public override void Write(byte[] buffer, int offset, int count) { throw new NotSupportedException(); }
    }
}
