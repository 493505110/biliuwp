using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;
using BiliBili.UWP.Modules.Playback;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace BiliBili.Tests
{
    [TestClass]
    public class PlaybackHttpStreamTests
    {
        private const string VideoUrl = "https://video.example/video.m4s";
        private const string Referer = "https://www.bilibili.com/";
        private const string UserAgent = "Playback-Test/1.0";

        [TestMethod]
        public async Task OpenPreservesHeadersAndDoesNotReadBodyBeforeFfmpegRequestsIt()
        {
            var body = new TrackingMemoryStream(new byte[] { 1, 2, 3, 4 });
            var callbacks = new List<string>();
            var handler = new ResponseHandler((request, _) =>
            {
                Assert.AreEqual("bytes=0-", request.Headers.Range.ToString());
                Assert.AreEqual(Referer, request.Headers.Referrer.AbsoluteUri);
                Assert.AreEqual(UserAgent, request.Headers.UserAgent.ToString());
                Assert.AreEqual("identity", request.Headers.AcceptEncoding.Single().Value);
                var response = Partial(body, 0, 4);
                response.RequestMessage = new HttpRequestMessage(HttpMethod.Get, "https://redirect.example/final.m4s");
                return response;
            });
            using (var client = new HttpClient(handler))
            using (var stream = await OpenAsync(client, (url, bytes) => callbacks.Add(url + ":" + bytes)))
            {
                Assert.AreEqual(4L, stream.Length);
                Assert.AreEqual("video/mp4", stream.ContentType);
                Assert.AreEqual(0, body.ReadCalls);
                Assert.AreEqual(0, callbacks.Count);
                Assert.AreEqual(0, await stream.ReadAsync(new byte[1], 0, 0));
                Assert.AreEqual(0, body.ReadCalls);
                var buffer = new byte[2];
                Assert.AreEqual(2, await stream.ReadAsync(buffer, 0, buffer.Length));
                CollectionAssert.AreEqual(new byte[] { 1, 2 }, buffer);
                CollectionAssert.AreEqual(new[] { "https://redirect.example/final.m4s:2" }, callbacks);
                Assert.AreEqual(2L, stream.Position);
                Assert.AreEqual(1, handler.RequestCount);
            }
        }

        [TestMethod]
        public async Task VideoAndAudioPayloadReadsFeedTheSameNetworkActivityWithoutBitrateEstimates()
        {
            var stats = new PlaybackNetworkStatistics(VideoUrl, "https://audio.example/audio.m4s");
            var handler = new ResponseHandler((request, _) =>
            {
                int length = request.RequestUri.Host == "audio.example" ? 2 * 1024 : 3 * 1024;
                return Partial(new MemoryStream(new byte[length]), 0, length);
            });
            using (var client = new HttpClient(handler))
            using (var video = await OpenAsync(client, (url, bytes) => stats.RecordDownload(false, url, bytes)))
            using (var audio = await PlaybackHttpStream.OpenAsync(client, "https://audio.example/audio.m4s", Referer,
                UserAgent, (url, bytes) => stats.RecordDownload(true, url, bytes)))
            {
                Assert.AreEqual(3 * 1024, await video.ReadAsync(new byte[4096], 0, 4096));
                Assert.AreEqual(2 * 1024, await audio.ReadAsync(new byte[4096], 0, 4096));
                stats.Sample(null, null);
                var snapshot = stats.GetSnapshot();
                Assert.AreEqual(5d, snapshot.NetworkActivitySamples.Single());
                Assert.IsNull(snapshot.VideoBitrateSamples.Single());
                Assert.IsNull(snapshot.AudioBitrateSamples.Single());
                stats.Sample(4000000, 128000);
                Assert.AreEqual(0d, stats.GetSnapshot().NetworkActivitySamples.Last());
            }
        }

        [TestMethod]
        public async Task SeekReopensAtRequestedOffsetAndCountsRepeatedDownloads()
        {
            var data = new byte[] { 0, 1, 2, 3, 4, 5 };
            var offsets = new List<long>();
            ulong downloaded = 0;
            var handler = new ResponseHandler((request, _) =>
            {
                long offset = request.Headers.Range.Ranges.Single().From.Value;
                offsets.Add(offset);
                return Partial(new MemoryStream(data.Skip((int)offset).ToArray()), offset, data.Length);
            });
            using (var client = new HttpClient(handler))
            using (var stream = await OpenAsync(client, (_, bytes) => downloaded += bytes))
            {
                var buffer = new byte[3];
                Assert.AreEqual(2, stream.Read(buffer, 0, 2));
                Assert.AreEqual(1L, stream.Seek(-1, SeekOrigin.Current));
                Assert.AreEqual(1, handler.RequestCount, "Seek should not download until the next read.");
                Assert.AreEqual(3, await stream.ReadAsync(buffer, 0, 3));
                CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, buffer);
                Assert.AreEqual(4L, stream.Seek(-2, SeekOrigin.End));
                Assert.AreEqual(2, stream.Read(buffer, 0, 3));
                CollectionAssert.AreEqual(new byte[] { 4, 5 }, buffer.Take(2).ToArray());
                Assert.AreEqual(6L, stream.Position);
                Assert.AreEqual(0, stream.Read(buffer, 0, 3));
                stream.Position = 0;
                Assert.AreEqual(1, stream.Read(buffer, 0, 1));
                CollectionAssert.AreEqual(new long[] { 0, 1, 0 }, offsets);
                Assert.AreEqual(8UL, downloaded);
                Assert.AreEqual(3, handler.RequestCount, "Seeking to the current position should reuse its response.");
            }
        }

        [TestMethod]
        public async Task IgnoredInitialRangeIsUnsupportedWithoutReadingTheBody()
        {
            var body = new TrackingMemoryStream(new byte[] { 2, 4, 6 });
            ulong downloaded = 0;
            var handler = new ResponseHandler((_, __) => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(body)
            });
            using (var client = new HttpClient(handler))
            {
                await Assert.ThrowsExceptionAsync<NotSupportedException>(() =>
                    OpenAsync(client, (_, bytes) => downloaded += bytes));
                Assert.AreEqual(0, body.ReadCalls);
                Assert.IsTrue(body.Disposed);
                Assert.AreEqual(0UL, downloaded);
                Assert.AreEqual(1, handler.RequestCount);
            }
        }

        [DataTestMethod]
        [DataRow("missing")]
        [DataRow("offset")]
        [DataRow("unit")]
        [DataRow("content-length")]
        public async Task InvalidInitialPartialResponsesAreRejected(string invalidHeader)
        {
            var handler = new ResponseHandler((_, __) =>
            {
                var response = Partial(new MemoryStream(new byte[4]), 0, 4);
                if (invalidHeader == "missing") response.Content.Headers.ContentRange = null;
                if (invalidHeader == "offset") response.Content.Headers.ContentRange = new ContentRangeHeaderValue(1, 3, 4);
                if (invalidHeader == "unit") response.Content.Headers.ContentRange.Unit = "items";
                if (invalidHeader == "content-length") response.Content.Headers.ContentLength = 3;
                return response;
            });
            using (var client = new HttpClient(handler))
                await ExpectIOExceptionAsync(() => OpenAsync(client));
        }

        [TestMethod]
        public async Task UnknownTotalLengthIsReportedAsUnsupportedWithoutReadingEntireResponse()
        {
            var bodies = new List<TrackingMemoryStream>();
            var handler = new ResponseHandler((_, __) =>
            {
                var body = new TrackingMemoryStream(new byte[4]);
                bodies.Add(body);
                var response = Partial(body, 0, 4);
                response.Content.Headers.ContentRange = new ContentRangeHeaderValue(0, 3);
                return response;
            });
            using (var client = new HttpClient(handler))
                await Assert.ThrowsExceptionAsync<NotSupportedException>(() => OpenAsync(client));
            Assert.IsTrue(bodies.All(body => body.ReadCalls == 0));
            Assert.IsTrue(bodies.All(body => body.Disposed));
        }

        [TestMethod]
        public async Task IgnoredRangeAtNonzeroPositionIsRejectedBeforeCountingWrongBytes()
        {
            ulong downloaded = 0;
            var handler = new ResponseHandler((_, count) => count == 1
                ? Partial(new MemoryStream(new byte[4]), 0, 4)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[4]) });
            using (var client = new HttpClient(handler))
            using (var stream = await OpenAsync(client, (_, bytes) => downloaded += bytes))
            {
                stream.Seek(2, SeekOrigin.Begin);
                await ExpectIOExceptionAsync(() => stream.ReadAsync(new byte[2], 0, 2));
                Assert.AreEqual(0UL, downloaded);
                Assert.AreEqual(2L, stream.Position);
            }
        }

        [TestMethod]
        public async Task ChangedResourceLengthAfterSeekIsRejected()
        {
            var handler = new ResponseHandler((request, count) =>
            {
                long offset = request.Headers.Range.Ranges.Single().From.Value;
                return Partial(new MemoryStream(new byte[count == 1 ? 4 : 6]), offset, count == 1 ? 4 : 8);
            });
            using (var client = new HttpClient(handler))
            using (var stream = await OpenAsync(client))
            {
                stream.Position = 2;
                await ExpectIOExceptionAsync(() => stream.ReadAsync(new byte[1], 0, 1));
                Assert.AreEqual(4L, stream.Length);
            }
        }

        [DataTestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public async Task EarlyEofAndReadFailureResumeFromAlreadyCountedPosition(bool throwOnSecondRead)
        {
            var offsets = new List<long>();
            ulong downloaded = 0;
            var handler = new ResponseHandler((request, count) =>
            {
                long offset = request.Headers.Range.Ranges.Single().From.Value;
                offsets.Add(offset);
                Stream body = count == 1
                    ? (Stream)new ShortResponseStream(new byte[] { 0, 1 }, throwOnSecondRead)
                    : new MemoryStream(new byte[] { 2, 3, 4, 5 });
                return Partial(body, offset, 6);
            });
            using (var client = new HttpClient(handler))
            using (var stream = await OpenAsync(client, (_, bytes) => downloaded += bytes))
            {
                var buffer = new byte[6];
                Assert.AreEqual(2, await stream.ReadAsync(buffer, 0, 6));
                Assert.AreEqual(4, await stream.ReadAsync(buffer, 2, 4));
                CollectionAssert.AreEqual(new byte[] { 0, 1, 2, 3, 4, 5 }, buffer);
                CollectionAssert.AreEqual(new long[] { 0, 2 }, offsets);
                Assert.AreEqual(6UL, downloaded);
                Assert.AreEqual(6L, stream.Position);
            }
        }

        [TestMethod]
        public async Task RepeatedPrematureEofStopsRetrying()
        {
            var handler = new ResponseHandler((request, _) => Partial(new MemoryStream(new byte[0]),
                request.Headers.Range.Ranges.Single().From.Value, 4));
            using (var client = new HttpClient(handler))
            using (var stream = await OpenAsync(client))
            {
                await ExpectIOExceptionAsync(() => stream.ReadAsync(new byte[4], 0, 4));
                Assert.IsTrue(handler.RequestCount >= 2 && handler.RequestCount <= 4,
                    "A permanently short response must not cause an unbounded reconnect loop.");
            }
        }

        [DataTestMethod]
        [DataRow("read-token")]
        [DataRow("cancel-pending")]
        [DataRow("dispose")]
        public async Task CancellationAndDisposalInterruptBlockedReadsWithoutRetrying(string mode)
        {
            var body = new BlockingReadStream();
            var handler = new ResponseHandler((_, __) => Partial(body, 0, 4));
            using (var client = new HttpClient(handler))
            using (var stream = await OpenAsync(client))
            using (var cancellation = new CancellationTokenSource())
            {
                var read = stream.ReadAsync(new byte[4], 0, 4, cancellation.Token);
                Assert.AreSame(body.Started.Task, await Task.WhenAny(body.Started.Task, Task.Delay(3000)),
                    "The response stream should have started reading.");
                if (mode == "read-token") cancellation.Cancel();
                if (mode == "cancel-pending") stream.CancelPendingReads();
                if (mode == "dispose") stream.Dispose();
                Assert.AreSame(read, await Task.WhenAny(read, Task.Delay(3000)),
                    "Cancellation must interrupt the response read promptly.");
                try
                {
                    await read;
                    Assert.Fail("The interrupted read must not succeed.");
                }
                catch (Exception ex) when (ex is OperationCanceledException || ex is ObjectDisposedException)
                {
                }
                Assert.AreEqual(1, handler.RequestCount, "Cancellation is not a reconnect condition.");
            }
            Assert.IsTrue(body.Disposed);
        }

        [TestMethod]
        public async Task DisposingInputDoesNotDisposeSharedHttpClient()
        {
            var handler = new ResponseHandler((_, __) => Partial(new MemoryStream(new byte[4]), 0, 4));
            using (var client = new HttpClient(handler))
            {
                var stream = await OpenAsync(client);
                stream.Dispose();
                stream.Dispose();
                Assert.IsFalse(handler.Disposed);
                using (var response = await client.GetAsync(VideoUrl, HttpCompletionOption.ResponseHeadersRead))
                    Assert.AreEqual(HttpStatusCode.PartialContent, response.StatusCode);
                Assert.AreEqual(2, handler.RequestCount);
            }
        }

        private static Task<PlaybackHttpStream> OpenAsync(HttpClient client, Action<string, ulong> callback = null)
        {
            return PlaybackHttpStream.OpenAsync(client, VideoUrl, Referer, UserAgent, callback ?? ((_, __) => { }));
        }

        private static async Task ExpectIOExceptionAsync(Func<Task> action)
        {
            try
            {
                await action();
                Assert.Fail("An invalid or interrupted HTTP media response must fail.");
            }
            catch (Exception exception) when (exception is IOException || exception is InvalidDataException)
            {
            }
        }

        private static HttpResponseMessage Partial(Stream body, long offset, long total)
        {
            var response = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new StreamContent(body) };
            response.Content.Headers.ContentRange = new ContentRangeHeaderValue(offset, total - 1, total);
            response.Content.Headers.ContentLength = total - offset;
            response.Content.Headers.ContentType = new MediaTypeHeaderValue("video/mp4");
            return response;
        }

        private sealed class ResponseHandler : HttpMessageHandler
        {
            private readonly Func<HttpRequestMessage, int, HttpResponseMessage> responseFactory;
            public int RequestCount { get; private set; }
            public bool Disposed { get; private set; }

            public ResponseHandler(Func<HttpRequestMessage, int, HttpResponseMessage> responseFactory)
            {
                this.responseFactory = responseFactory;
            }

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
            {
                token.ThrowIfCancellationRequested();
                var response = responseFactory(request, ++RequestCount);
                if (response.RequestMessage == null) response.RequestMessage = request;
                return Task.FromResult(response);
            }

            protected override void Dispose(bool disposing)
            {
                Disposed = true;
                base.Dispose(disposing);
            }
        }

        private sealed class TrackingMemoryStream : MemoryStream
        {
            public int ReadCalls { get; private set; }
            public bool Disposed { get; private set; }

            public TrackingMemoryStream(byte[] bytes) : base(bytes) { }

            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken token)
            {
                ReadCalls++;
                return base.ReadAsync(buffer, offset, count, token);
            }

            protected override void Dispose(bool disposing)
            {
                Disposed = true;
                base.Dispose(disposing);
            }
        }

        private sealed class ShortResponseStream : MemoryStream
        {
            private readonly bool throwAtEnd;

            public ShortResponseStream(byte[] bytes, bool throwAtEnd) : base(bytes)
            {
                this.throwAtEnd = throwAtEnd;
            }

            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken token)
            {
                if (throwAtEnd && Position == Length) throw new IOException("Simulated interrupted response.");
                return base.ReadAsync(buffer, offset, count, token);
            }
        }

        private sealed class BlockingReadStream : Stream
        {
            private readonly CancellationTokenSource disposed = new CancellationTokenSource();
            public TaskCompletionSource<bool> Started { get; } = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            public bool Disposed { get; private set; }
            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

            public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken token)
            {
                Started.TrySetResult(true);
                using (var linked = CancellationTokenSource.CreateLinkedTokenSource(token, disposed.Token))
                    await Task.Delay(Timeout.Infinite, linked.Token).ConfigureAwait(false);
                return 0;
            }

            protected override void Dispose(bool disposing)
            {
                Disposed = true;
                disposed.Cancel();
                base.Dispose(disposing);
            }

            public override void Flush() { }
            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }
    }
}
