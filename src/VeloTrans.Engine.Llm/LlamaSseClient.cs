using System.Text;
using System.Text.Json;
using VeloTrans.Core.Configuration;

namespace VeloTrans.Engine.Llm;

/// <summary>llama-server 返回了错误载荷（如推理 OOM），或在流式响应结束前断开。</summary>
public sealed class LlamaServerException : Exception
{
    public LlamaServerException(string message) : base(message)
    {
    }

    public LlamaServerException(string message, Exception innerException) : base(message, innerException)
    {
    }
}

/// <summary>
/// llama-server <c>/v1/chat/completions</c> SSE 客户端：<c>ResponseHeadersRead</c> 边读边解析 <c>data: {...}</c>，
/// 逐个产出 <c>choices[0].delta.content</c> 增量。取消令牌触发时立即中止 HTTP 流。
/// 走 chat 接口是为了让 llama-server 自动套用模型内嵌的 chat_template（裸调 <c>/completion</c> 只会续写）。
/// </summary>
public sealed class LlamaSseClient
{
    private const string EndpointPath = "v1/chat/completions";
    private const int MaxErrorBodyChars = 500;

    private readonly HttpClient _httpClient;

    public LlamaSseClient(HttpClient httpClient)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
    }

    /// <summary>
    /// 发起流式补全。<paramref name="baseUri"/> 形如 <c>http://127.0.0.1:port/</c>，
    /// 请求发往 <c>{baseUri}v1/chat/completions</c>。
    /// </summary>
    /// <exception cref="LlamaServerException">HTTP 非 2xx，或服务端在流中返回 <c>error</c> 载荷。</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> 被取消。</exception>
    public async IAsyncEnumerable<string> StreamCompletionAsync(
        Uri baseUri,
        string prompt,
        int maxTokens,
        LlmConfig config,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(baseUri);
        ArgumentNullException.ThrowIfNull(config);
        ArgumentException.ThrowIfNullOrEmpty(prompt);
        ct.ThrowIfCancellationRequested(); // 已取消的请求不发出 HTTP

        Uri endpoint = new(baseUri, EndpointPath);

        // 不传 system 消息，仅单条 user 消息，由 llama-server 套用内嵌 chat_template；
        // cache_prompt=false 避免提示词缓存占用显存。
        string payload = JsonSerializer.Serialize(new
        {
            messages = new[] { new { role = "user", content = prompt } },
            stream = true,
            max_tokens = maxTokens,
            temperature = config.Temperature,
            top_p = config.TopP,
            top_k = config.TopK,
            min_p = config.MinP,
            repeat_penalty = config.RepeatPenalty,
            cache_prompt = false,
        });

        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json"),
        };

        // 只等响应头，正文以流方式读取，首字不必等整段生成完。
        using HttpResponseMessage response = await _httpClient
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            string body = await ReadBodyAsync(response, ct).ConfigureAwait(false);
            string detail = ExtractErrorMessage(body) ?? body;
            throw new LlamaServerException(
                $"llama-server /{EndpointPath} 返回 HTTP {(int)response.StatusCode}：{Truncate(detail)}");
        }

        await using Stream stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var reader = new StreamReader(stream, Encoding.UTF8);

        while (true)
        {
            ct.ThrowIfCancellationRequested();

            // ct 取消时 ReadLineAsync 立即中止底层 HTTP 流并抛 OperationCanceledException。
            string? line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
            if (line is null)
            {
                yield break; // 服务端关闭连接：流结束
            }

            if (!TryParseDataLine(line, out string? content, out bool stop, out string? error))
            {
                continue;
            }

            if (error is not null)
            {
                throw new LlamaServerException($"llama-server 推理失败：{error}");
            }

            if (!string.IsNullOrEmpty(content))
            {
                yield return content;
            }

            if (stop)
            {
                yield break;
            }
        }
    }

    /// <summary>
    /// 解析一行 OpenAI 风格 SSE：<c>data:</c> 之后是 JSON 时提取 <c>choices[0].delta.content</c> 与
    /// <c>choices[0].finish_reason</c>（非 null 即 <paramref name="stop"/>）以及 <c>error</c>；
    /// <c>data: [DONE]</c> 返回 true 且 <paramref name="stop"/> 为 true。
    /// 空行、注释行（<c>:</c> 开头）、非 <c>data:</c> 行与非法 JSON 一律返回 false。
    /// </summary>
    public static bool TryParseDataLine(string? line, out string? content, out bool stop, out string? error)
    {
        content = null;
        stop = false;
        error = null;

        if (line is null)
        {
            return false;
        }

        // 去掉行首 BOM 与空白
        string trimmed = line.TrimStart('﻿', ' ', '\t');
        if (trimmed.Length == 0 || trimmed[0] == ':')
        {
            return false; // 空行 / 注释行
        }

        if (!trimmed.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            return false; // event: / id: / retry: 等无关字段
        }

        string data = trimmed.Substring(5).Trim();
        if (data.Length == 0)
        {
            return false;
        }

        if (data == "[DONE]")
        {
            stop = true;
            return true;
        }

        if (data[0] != '{')
        {
            return false;
        }

        try
        {
            using JsonDocument document = JsonDocument.Parse(data);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            foreach (JsonProperty property in document.RootElement.EnumerateObject())
            {
                switch (property.Name)
                {
                    case "error" when property.Value.ValueKind == JsonValueKind.Object
                                     && property.Value.TryGetProperty("message", out JsonElement message)
                                     && message.ValueKind == JsonValueKind.String:
                        error = message.GetString();
                        break;
                    case "error" when property.Value.ValueKind == JsonValueKind.String:
                        error = property.Value.GetString();
                        break;
                    case "choices" when property.Value.ValueKind == JsonValueKind.Array:
                        ParseFirstChoice(property.Value, ref content, ref stop);
                        break;
                }
            }

            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static void ParseFirstChoice(JsonElement choices, ref string? content, ref bool stop)
    {
        if (choices.GetArrayLength() == 0 || choices[0].ValueKind != JsonValueKind.Object)
        {
            return;
        }

        JsonElement choice = choices[0];

        if (choice.TryGetProperty("delta", out JsonElement delta) && delta.ValueKind == JsonValueKind.Object
            && delta.TryGetProperty("content", out JsonElement deltaContent)
            && deltaContent.ValueKind == JsonValueKind.String)
        {
            content = deltaContent.GetString();
        }

        if (choice.TryGetProperty("finish_reason", out JsonElement finishReason)
            && finishReason.ValueKind != JsonValueKind.Null)
        {
            stop = true;
        }
    }

    private static async Task<string> ReadBodyAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            return await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return string.Empty;
        }
    }

    /// <summary>错误正文形如 <c>{"error":{"code":500,"message":"..."}}</c>，尽量取出其中的 message。</summary>
    internal static string? ExtractErrorMessage(string? body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return null;
        }

        try
        {
            using JsonDocument document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("error", out JsonElement error))
            {
                if (error.ValueKind == JsonValueKind.String)
                {
                    return error.GetString();
                }

                if (error.ValueKind == JsonValueKind.Object
                    && error.TryGetProperty("message", out JsonElement message)
                    && message.ValueKind == JsonValueKind.String)
                {
                    return message.GetString();
                }
            }
        }
        catch (JsonException)
        {
            // 非 JSON 正文，原样返回
        }

        return null;
    }

    private static string Truncate(string text)
    {
        string oneLine = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return oneLine.Length <= MaxErrorBodyChars ? oneLine : oneLine[..MaxErrorBodyChars] + "…";
    }
}
