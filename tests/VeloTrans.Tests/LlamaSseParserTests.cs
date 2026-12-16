using System.Net;
using System.Text;
using System.Text.Json;
using VeloTrans.Core.Configuration;
using VeloTrans.Engine.Llm;
using Xunit;

namespace VeloTrans.Tests;

public class LlamaSseParserTests
{
    private static readonly Uri BaseUri = new("http://127.0.0.1:12345/");

    private static LlmConfig Config => new()
    {
        Temperature = 0.7,
        TopP = 0.6,
        TopK = 20,
        MinP = 0.0,
        RepeatPenalty = 1.05,
    };

    private static LlamaSseClient CreateClient(FakeHandler handler)
    {
        return new LlamaSseClient(new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan });
    }

    /// <summary>把 SSE 文本按每块最多 <paramref name="chunkSize"/> 字节切开，模拟网络分片。</summary>
    private static ChunkedStream StreamOf(string sse, int chunkSize)
    {
        return new ChunkedStream(Encoding.UTF8.GetBytes(sse), chunkSize);
    }

    private const string Done = "data: [DONE]\n\n";

    /// <summary>一帧 OpenAI 流式块：<c>choices[0].delta.content</c>，<paramref name="finishReason"/> 非 null 表示收尾帧。</summary>
    private static string Event(string? content, string? finishReason = null)
    {
        return "data: " + JsonSerializer.Serialize(new
        {
            id = "chatcmpl-abc",
            @object = "chat.completion.chunk",
            created = 1700000000,
            model = "Hy-MT3",
            system_fingerprint = "bp",
            choices = new[]
            {
                new
                {
                    index = 0,
                    delta = new { role = "assistant", content },
                    logprobs = (object?)null,
                    finish_reason = finishReason,
                },
            },
        }) + "\n\n";
    }

    /// <summary>首帧：只有 role，没有 content。</summary>
    private static string RoleEvent()
    {
        return "data: {\"choices\":[{\"index\":0,\"delta\":{\"role\":\"assistant\"},\"finish_reason\":null}]}\n\n";
    }

    private static async Task<List<string>> CollectAsync(IAsyncEnumerable<string> source, CancellationToken ct = default)
    {
        var chunks = new List<string>();
        await foreach (string chunk in source.WithCancellation(ct))
        {
            chunks.Add(chunk);
        }

        return chunks;
    }

    // ------------------------------------------------------------ TryParseDataLine

    [Fact]
    public void TryParseDataLine_ExtractsContentStopAndError()
    {
        Assert.True(LlamaSseClient.TryParseDataLine(Event("你好"), out string? c1, out bool s1, out _));
        Assert.Equal("你好", c1);
        Assert.False(s1);

        Assert.True(LlamaSseClient.TryParseDataLine("data:{\"choices\":[{\"delta\":{\"content\":\"!\"},\"finish_reason\":null}]}", out string? c2, out _, out _));
        Assert.Equal("!", c2);

        // 收尾帧：finish_reason 非null，delta 里可能仍有最后一段 content。
        Assert.True(LlamaSseClient.TryParseDataLine(Event("。", "stop"), out string? c3, out bool s3, out _));
        Assert.Equal("。", c3);
        Assert.True(s3);

        Assert.True(LlamaSseClient.TryParseDataLine(Event(null, "length"), out string? c5, out bool s5, out _));
        Assert.Null(c5);
        Assert.True(s5);

        Assert.True(LlamaSseClient.TryParseDataLine("DATA: {\"choices\":[{\"delta\":{\"content\":\"x\"},\"finish_reason\":null}]}", out string? c4, out _, out _));
        Assert.Equal("x", c4);
    }

    [Fact]
    public void TryParseDataLine_RoleOnlyFrame_HasNoContentAndDoesNotStop()
    {
        Assert.True(LlamaSseClient.TryParseDataLine(RoleEvent(), out string? content, out bool stop, out _));
        Assert.Null(content);
        Assert.False(stop);
    }

    [Fact]
    public void TryParseDataLine_DoneMarker_StopsStream()
    {
        Assert.True(LlamaSseClient.TryParseDataLine("data: [DONE]", out string? content, out bool stop, out string? error));
        Assert.Null(content);
        Assert.Null(error);
        Assert.True(stop);

        Assert.True(LlamaSseClient.TryParseDataLine("  data:[DONE]  ", out _, out bool stop2, out _));
        Assert.True(stop2);
    }

    [Fact]
    public void TryParseDataLine_IgnoresNativeCompletionShape_AndBrokenChoices()
    {
        // 旧 /completion 的顶层 content 不应再被识别。
        Assert.True(LlamaSseClient.TryParseDataLine("data: {\"content\":\"legacy\",\"stop\":false}", out string? legacy, out bool legacyStop, out _));
        Assert.Null(legacy);
        Assert.False(legacyStop);

        Assert.True(LlamaSseClient.TryParseDataLine("data: {\"choices\":[]}", out _, out bool emptyStop, out _));
        Assert.False(emptyStop);

        Assert.True(LlamaSseClient.TryParseDataLine("data: {\"choices\":[{\"delta\":{\"content\":123},\"finish_reason\":\"stop\"}]}", out string? numberContent, out bool numberStop, out _));
        Assert.Null(numberContent);
        Assert.True(numberStop);

        // 只看 choices[0]，后续 choice 不产出。
        Assert.True(LlamaSseClient.TryParseDataLine(
            "data: {\"choices\":[{\"delta\":{},\"finish_reason\":null},{\"delta\":{\"content\":\"other\"},\"finish_reason\":\"stop\"}]}",
            out string? other, out bool otherStop, out _));
        Assert.Null(other);
        Assert.False(otherStop);
    }

    [Fact]
    public void TryParseDataLine_ExtractsErrorPayload()
    {
        Assert.True(LlamaSseClient.TryParseDataLine(
            "data: {\"error\":{\"code\":500,\"message\":\"out of memory\",\"type\":\"server_error\"}}",
            out string? content, out bool stop, out string? error));

        Assert.Null(content);
        Assert.False(stop);
        Assert.Equal("out of memory", error);

        Assert.True(LlamaSseClient.TryParseDataLine(
            "data: {\"error\":\"Model does not support chat template\"}",
            out _, out _, out string? stringError));
        Assert.Equal("Model does not support chat template", stringError);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(": keep-alive comment")]
    [InlineData("event: completion")]
    [InlineData("id: 7")]
    [InlineData("retry: 1000")]
    [InlineData("data:")]
    [InlineData("data: not json")]
    [InlineData("data: [1,2,3]")]
    [InlineData("data: {\"choices\":[{\"delta\":{\"content\":")]
    public void TryParseDataLine_IgnoresInvalidLines(string? line)
    {
        Assert.False(LlamaSseClient.TryParseDataLine(line, out _, out _, out _));
    }

    [Fact]
    public void TryParseDataLine_ToleratesLeadingBom()
    {
        Assert.True(LlamaSseClient.TryParseDataLine("﻿data: {\"choices\":[{\"delta\":{\"content\":\"a\"},\"finish_reason\":null}]}", out string? content, out _, out _));
        Assert.Equal("a", content);
    }

    // ------------------------------------------------------------ 流式请求

    [Fact]
    public async Task StreamCompletionAsync_StandardChunks_AreYieldedInOrder()
    {
        string sse =
            ": comment\n\n" +
            RoleEvent() +
            "event: ping\n" +
            Event("Hello") +
            "\r\n" +
            Event(", ") +
            "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"world\"},\"finish_reason\":null}],\"timings\":{\"predicted_n\":2}}\n" +
            "\n" +
            Event("!", "stop") +
            Event("AFTER-STOP-MUST-NOT-APPEAR") +
            Done;

        using var handler = new FakeHandler((_, _) => Task.FromResult(Response(StreamOf(sse, chunkSize: 3))));
        LlamaSseClient client = CreateClient(handler);

        List<string> chunks = await CollectAsync(client.StreamCompletionAsync(BaseUri, "hi", 32, Config, CancellationToken.None));

        Assert.Equal(new[] { "Hello", ", ", "world", "!" }, chunks);
    }

    [Fact]
    public async Task StreamCompletionAsync_BaseUriWithoutTrailingSlash_RelativeEndpointStillResolves()
    {
        using var handler = new FakeHandler((_, _) => Task.FromResult(Response(StreamOf(Event("你好，世界！", "stop") + Done, 64))));
        LlamaSseClient client = CreateClient(handler);

        // HttpClient.BaseAddress 形如 http://127.0.0.1:port/ 时相对路径 "v1/chat/completions" 直接拼接在该目录下。
        Assert.Equal(new[] { "你好，世界！" }, await CollectAsync(
            client.StreamCompletionAsync(new Uri("http://127.0.0.1:12345/"), "p", 8, Config, CancellationToken.None)));
        Assert.Equal("http://127.0.0.1:12345/v1/chat/completions", Assert.Single(handler.Requests).Uri.ToString());
    }

    [Fact]
    public async Task StreamCompletionAsync_ChineseUtf8_SurvivesByteSplitInsideMultibyteChar()
    {
        string sse = Event("今天") + Event("天气") + Event("真") + Event("好。", "stop") + Event("多", "stop");

        // 每次只读 1 字节：汉字的 3 个 UTF-8 字节必然被拆到不同的读取里。
        using var handler = new FakeHandler((_, _) => Task.FromResult(Response(StreamOf(sse, chunkSize: 1))));
        LlamaSseClient client = CreateClient(handler);

        string result = string.Concat(await CollectAsync(client.StreamCompletionAsync(BaseUri, "prompt", 256, Config, CancellationToken.None)));

        Assert.Equal("今天天气真好。", result);
    }

    [Fact]
    public async Task StreamCompletionAsync_RequestCarriesSpecifiedSamplingParameters()
    {
        using var handler = new FakeHandler((_, _) => Task.FromResult(Response(StreamOf(RoleEvent() + Event("x", "stop") + Done, 64))));
        LlamaSseClient client = CreateClient(handler);
        var config = new LlmConfig { Temperature = 0.42, TopP = 0.33, TopK = 7, MinP = 0.11, RepeatPenalty = 1.23 };

        await CollectAsync(client.StreamCompletionAsync(BaseUri, "Translate this", 321, config, CancellationToken.None));

        RequestCapture captured = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, captured.Method);
        Assert.Equal("http://127.0.0.1:12345/v1/chat/completions", captured.Uri.ToString());
        Assert.Equal("application/json", captured.ContentType?.Split(';')[0]);

        using JsonDocument body = JsonDocument.Parse(captured.Body!);
        JsonElement root = body.RootElement;

        // 不传 system 消息，仅单条 user 消息，由 llama-server 套用内嵌 chat_template。
        Assert.False(root.TryGetProperty("prompt", out _));
        Assert.False(root.TryGetProperty("system", out _));
        JsonElement messages = root.GetProperty("messages");
        Assert.Equal(1, messages.GetArrayLength());
        Assert.Equal("user", messages[0].GetProperty("role").GetString());
        Assert.Equal("Translate this", messages[0].GetProperty("content").GetString());

        Assert.True(root.GetProperty("stream").GetBoolean());
        Assert.Equal(321, root.GetProperty("max_tokens").GetInt32());
        Assert.False(root.TryGetProperty("n_predict", out _));
        Assert.Equal(0.42, root.GetProperty("temperature").GetDouble());
        Assert.Equal(0.33, root.GetProperty("top_p").GetDouble());
        Assert.Equal(7, root.GetProperty("top_k").GetInt32());
        Assert.Equal(0.11, root.GetProperty("min_p").GetDouble());
        Assert.Equal(1.23, root.GetProperty("repeat_penalty").GetDouble());
        Assert.False(root.GetProperty("cache_prompt").GetBoolean());
    }

    [Fact]
    public async Task StreamCompletionAsync_FinishReasonEndsStream_BeforeLaterEvents()
    {
        string sse = Event("a") + RoleEvent() + Event("b", "stop") + Event("c") + Event("d", "stop") + Done;

        using var handler = new FakeHandler((_, _) => Task.FromResult(Response(StreamOf(sse, 4096))));
        LlamaSseClient client = CreateClient(handler);

        Assert.Equal(new[] { "a", "b" }, await CollectAsync(client.StreamCompletionAsync(BaseUri, "p", 8, Config, CancellationToken.None)));
    }

    [Fact]
    public async Task StreamCompletionAsync_DoneMarkerEndsStream_EvenWithoutFinishReason()
    {
        // 服务端只发 [DONE] 没发 finish_reason 帧：必须在 [DONE] 处停下，不读后续内容。
        string sse = RoleEvent() + Event("a") + Event("b") + Done + "data: {\"choices\":[{\"delta\":{\"content\":\"AFTER-DONE\"}}]}\n\n";

        using var handler = new FakeHandler((_, _) => Task.FromResult(Response(StreamOf(sse, 4096))));

        Assert.Equal(new[] { "a", "b" }, await CollectAsync(CreateClient(handler).StreamCompletionAsync(BaseUri, "p", 8, Config, CancellationToken.None)));
    }

    [Fact]
    public async Task StreamCompletionAsync_LengthFinishReasonEmitsLastDeltaThenEnds()
    {
        string sse = Event("trun", "length") + Event("cated");

        using var handler = new FakeHandler((_, _) => Task.FromResult(Response(StreamOf(sse, 4096))));

        Assert.Equal(new[] { "trun" }, await CollectAsync(CreateClient(handler).StreamCompletionAsync(BaseUri, "p", 8, Config, CancellationToken.None)));
    }

    [Fact]
    public async Task StreamCompletionAsync_ServerClosesConnectionWithoutStop_EndsCleanly()
    {
        using var handler = new FakeHandler((_, _) => Task.FromResult(Response(StreamOf(Event("a") + Event("b"), 4096))));

        List<string> chunks = await CollectAsync(CreateClient(handler).StreamCompletionAsync(BaseUri, "p", 8, Config, CancellationToken.None));

        Assert.Equal(new[] { "a", "b" }, chunks);
    }

    [Fact]
    public async Task StreamCompletionAsync_EmptyContentAndMalformedEvents_AreSkipped()
    {
        string sse = Event(null) + Event("") + "data: {broken\n" + Event("ok", "stop");

        using var handler = new FakeHandler((_, _) => Task.FromResult(Response(StreamOf(sse, 5))));

        Assert.Equal(new[] { "ok" }, await CollectAsync(CreateClient(handler).StreamCompletionAsync(BaseUri, "p", 8, Config, CancellationToken.None)));
    }

    // ------------------------------------------------------------ 取消

    [Fact]
    public async Task StreamCompletionAsync_CancelMidStream_ThrowsOperationCanceled_AndAbortsHttpStream()
    {
        using var cts = new CancellationTokenSource();
        BlockingStream stream = new(Encoding.UTF8.GetBytes(Event("first") + Event("never")), 4096);
        using var handler = new FakeHandler((_, _) => Task.FromResult(Response(stream)));
        LlamaSseClient client = CreateClient(handler);

        var received = new List<string>();
        Task eat = Task.Run(async () =>
        {
            await foreach (string chunk in client.StreamCompletionAsync(BaseUri, "p", 8, Config, cts.Token))
            {
                received.Add(chunk);
                cts.Cancel(); // 拿到第一个增量后立即抢占
            }
        });

        OperationCanceledException ex = await Assert.ThrowsAsync<OperationCanceledException>(() => eat);
        Assert.True(ex.CancellationToken.IsCancellationRequested);
        Assert.Equal(new[] { "first" }, received);
        Assert.True(stream.Disposed, "取消后底层 HTTP 流应被立即释放");
    }

    [Fact]
    public async Task StreamCompletionAsync_CancellationDuringBlockedRead_ReturnsPromptly()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        BlockingStream stream = new(Encoding.UTF8.GetBytes(Event("never")), 4096);
        using var handler = new FakeHandler((_, _) => Task.FromResult(Response(stream)));
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => CollectAsync(CreateClient(handler).StreamCompletionAsync(BaseUri, "p", 8, Config, cts.Token)));

        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(5), $"取消后应立即返回，实际耗时 {stopwatch.ElapsedMilliseconds} ms");
        Assert.True(stream.Disposed);
    }

    [Fact]
    public async Task StreamCompletionAsync_CancelledBeforeStart_SendsNothingAndThrows()
    {
        using var handler = new FakeHandler((_, _) => Task.FromResult(Response(StreamOf(Event("x", "stop") + Done, 64))));
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => CollectAsync(CreateClient(handler).StreamCompletionAsync(BaseUri, "p", 8, Config, cts.Token)));

        Assert.Empty(handler.Requests);
    }

    // ------------------------------------------------------------ 错误

    [Fact]
    public async Task StreamCompletionAsync_ErrorEventInStream_ThrowsLlamaServerException()
    {
        string sse = Event("partial") + "data: {\"error\":{\"code\":500,\"message\":\"ggml_vulkan: out of memory\",\"type\":\"server_error\"}}\n\n" + Event("ignored", "stop") + Done;

        using var handler = new FakeHandler((_, _) => Task.FromResult(Response(StreamOf(sse, 8))));

        LlamaServerException ex = await Assert.ThrowsAsync<LlamaServerException>(
            () => CollectAsync(CreateClient(handler).StreamCompletionAsync(BaseUri, "p", 8, Config, CancellationToken.None)));

        Assert.Contains("out of memory", ex.Message);
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError, "{\"error\":{\"code\":500,\"message\":\"boom\"}}", "boom")]
    [InlineData(HttpStatusCode.ServiceUnavailable, "server busy", "server busy")]
    [InlineData(HttpStatusCode.BadRequest, "not json", "not json")]
    public async Task StreamCompletionAsync_NonSuccessStatusCode_ThrowsWithStatusAndBody(HttpStatusCode status, string body, string expectedDetail)
    {
        using var handler = new FakeHandler((_, _) => Task.FromResult(new HttpResponseMessage(status)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        }));

        LlamaServerException ex = await Assert.ThrowsAsync<LlamaServerException>(
            () => CollectAsync(CreateClient(handler).StreamCompletionAsync(BaseUri, "p", 8, Config, CancellationToken.None)));

        Assert.Contains(((int)status).ToString(), ex.Message);
        Assert.Contains(expectedDetail, ex.Message);
    }

    [Fact]
    public void Constructor_NullHttpClient_Throws()
    {
        Assert.Throws<ArgumentNullException>(() => new LlamaSseClient(null!));
    }

    // ------------------------------------------------------------ 测试替身

    private sealed record RequestCapture(HttpMethod Method, Uri Uri, string? ContentType, string? Body);

    private sealed class FakeHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        private readonly List<RequestCapture> _requests = [];

        public IReadOnlyList<RequestCapture> Requests => _requests;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            _requests.Add(new RequestCapture(
                request.Method,
                request.RequestUri!,
                request.Content?.Headers.ContentType?.MediaType,
                request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken)));

            return await send(request, cancellationToken);
        }
    }

    private static HttpResponseMessage Response(Stream content)
    {
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(content),
        };
    }

    /// <summary>每次 Read 最多返回 <c>chunkSize</c> 字节的只读流，模拟网络分片。</summary>
    private class ChunkedStream : Stream
    {
        private readonly byte[] _data;
        private readonly int _chunkSize;
        private int _position;

        public ChunkedStream(byte[] data, int chunkSize)
        {
            _data = data;
            _chunkSize = Math.Max(1, chunkSize);
        }

        public bool Disposed { get; private set; }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count)
        {
            int n = Math.Min(Math.Min(count, _chunkSize), _data.Length - _position);
            Array.Copy(_data, _position, buffer, offset, n);
            _position += n;
            return n;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int n = Math.Min(Math.Min(buffer.Length, _chunkSize), _data.Length - _position);
            if (n > 0)
            {
                _data.AsMemory(_position, n).CopyTo(buffer);
                _position += n;
                return n;
            }

            return await OnExhaustedAsync(cancellationToken);
        }

        /// <summary>数据读尽后的行为；默认按 EOF 返回 0。</summary>
        protected virtual ValueTask<int> OnExhaustedAsync(CancellationToken cancellationToken) => new(0);

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
        }
    }

    /// <summary>发完已有数据后一直阻塞到令牌取消（模拟服务端挂起不产出），取消时抛 <see cref="OperationCanceledException"/>。</summary>
    private sealed class BlockingStream(byte[] data, int chunkSize) : ChunkedStream(data, chunkSize)
    {
        protected override async ValueTask<int> OnExhaustedAsync(CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }
    }
}

