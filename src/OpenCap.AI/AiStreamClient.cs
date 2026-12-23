using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace OpenCap.AI;

public enum AiProtocol { Anthropic, Responses }
public sealed record AiModelList(IReadOnlyList<string> Models, bool HasMore);
public sealed record AiConnection(AiProtocol Protocol, string BaseUrl, string Model)
{
    public Uri Endpoint()
    {
        Uri uri = BaseEndpoint();
        if (string.IsNullOrWhiteSpace(Model) || Model.Length > 512) throw new ArgumentException("请填写有效的模型名称。");
        return new Uri(uri.AbsoluteUri.TrimEnd('/') + (Protocol == AiProtocol.Anthropic ? "/messages" : "/responses"));
    }

    public Uri ModelsEndpoint() => new(BaseEndpoint().AbsoluteUri.TrimEnd('/') + "/models");

    private Uri BaseEndpoint()
    {
        if (!Uri.TryCreate(BaseUrl?.Trim(), UriKind.Absolute, out Uri? uri) || string.IsNullOrWhiteSpace(uri.Host)
            || (uri.Scheme != Uri.UriSchemeHttps && !(uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback))
            || !string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
            throw new ArgumentException("远程 AI 地址必须使用 HTTPS；仅本机地址允许 HTTP，地址中不能包含凭据或查询参数。");
        if (Protocol is not (AiProtocol.Anthropic or AiProtocol.Responses)) throw new ArgumentOutOfRangeException(nameof(Protocol));
        if (Protocol == AiProtocol.Anthropic && string.Equals(uri.Host, "api.deepseek.com", StringComparison.OrdinalIgnoreCase))
        {
            string trimmed = uri.AbsoluteUri.TrimEnd('/');
            if (trimmed.EndsWith("/anthropic", StringComparison.OrdinalIgnoreCase))
                uri = new Uri(trimmed + "/v1");
        }
        return uri;
    }
}

/// <summary>Streams only explicit text requests; a terminal provider success is required.</summary>
public sealed class AiStreamClient(Func<AiConnection, HttpMessageHandler>? handlerFactory = null)
{
    private const int MaximumEvent = 524_288;
    private const int MaximumOutput = 2_000_000;

    public async Task<string> GenerateAsync(AiConnection connection, string apiKey, string system, string prompt,
        Action<string>? onDelta = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(system);
        ArgumentNullException.ThrowIfNull(prompt);
        if (system.Length > 100_000 || prompt.Length > 100_000) throw new InvalidDataException("AI 请求文字超过限制。");
        Uri endpoint = connection.Endpoint();
        using HttpMessageHandler handler = handlerFactory?.Invoke(connection) ?? new HttpClientHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = !endpoint.IsLoopback
        };
        using var client = new HttpClient(handler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(180));
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        AddAuthentication(request, connection, apiKey);
        request.Content = new ByteArrayContent(CreateBody(connection, system, prompt));
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        try
        {
            using HttpResponseMessage response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) throw new IOException($"AI 服务返回 HTTP {(int)response.StatusCode}；已有内容未修改。");
            await using Stream stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            string? mediaType = response.Content.Headers.ContentType?.MediaType;
            // Some compatible gateways ignore stream=true and return a whole
            // JSON document, occasionally with a generic content type.
            if (!string.Equals(mediaType, "text/event-stream", StringComparison.OrdinalIgnoreCase))
            {
                byte[] json = await ReadBoundedAsync(stream, MaximumOutput * 4, timeout.Token).ConfigureAwait(false);
                using JsonDocument document = JsonDocument.Parse(json);
                string answer = ParseFinal(connection.Protocol, document.RootElement);
                timeout.Token.ThrowIfCancellationRequested();
                onDelta?.Invoke(answer);
                timeout.Token.ThrowIfCancellationRequested();
                return answer;
            }
            return await ReadEventsAsync(stream, connection.Protocol, onDelta, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException error) when (!cancellationToken.IsCancellationRequested)
        { throw new TimeoutException("AI 请求超时；已有内容未修改。", error); }
        catch (JsonException error) { throw new InvalidDataException("AI 返回的数据格式无效；已有内容未修改。", error); }
    }

    public async Task<AiModelList> ListModelsAsync(AiConnection connection, string apiKey,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        Uri endpoint = connection.ModelsEndpoint();
        using HttpMessageHandler handler = handlerFactory?.Invoke(connection) ?? new HttpClientHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = !endpoint.IsLoopback
        };
        using var client = new HttpClient(handler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        AddAuthentication(request, connection, apiKey);
        try
        {
            using HttpResponseMessage response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) throw new IOException($"AI 服务返回 HTTP {(int)response.StatusCode}，未取得模型列表。");
            await using Stream stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            byte[] bytes = await ReadBoundedAsync(stream, 4 * 1024 * 1024, timeout.Token).ConfigureAwait(false);
            using JsonDocument document = JsonDocument.Parse(bytes);
            if (!TryProperty(document.RootElement, "data", out JsonElement data) || data.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException("AI 服务未返回可识别的模型列表。");
            var models = new SortedSet<string>(StringComparer.Ordinal);
            foreach (JsonElement item in data.EnumerateArray())
            {
                cancellationToken.ThrowIfCancellationRequested();
                string? id = StringProperty(item, "id");
                if (string.IsNullOrWhiteSpace(id) || id.Length > 512 || id.Any(char.IsControl)) continue;
                models.Add(id);
                if (models.Count > 1000) throw new InvalidDataException("模型列表超过数量限制。");
            }
            bool more = TryProperty(document.RootElement, "has_more", out JsonElement hasMore) && hasMore.ValueKind == JsonValueKind.True;
            timeout.Token.ThrowIfCancellationRequested();
            return new AiModelList(models.ToArray(), more);
        }
        catch (OperationCanceledException error) when (!cancellationToken.IsCancellationRequested)
        { throw new TimeoutException("获取模型列表超时。", error); }
        catch (JsonException error) { throw new InvalidDataException("AI 模型列表格式无效。", error); }
    }

    private static void AddAuthentication(HttpRequestMessage request, AiConnection connection, string apiKey)
    {
        if (!string.IsNullOrEmpty(apiKey))
        {
            if (apiKey.Contains('\r') || apiKey.Contains('\n')) throw new ArgumentException("API Key 格式无效。");
            if (connection.Protocol == AiProtocol.Anthropic) request.Headers.TryAddWithoutValidation("x-api-key", apiKey);
            else request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + apiKey);
        }
        if (connection.Protocol == AiProtocol.Anthropic) request.Headers.TryAddWithoutValidation("anthropic-version", "2023-06-01");
    }

    private static byte[] CreateBody(AiConnection connection, string system, string prompt)
    {
        using var output = new MemoryStream();
        using (var writer = new Utf8JsonWriter(output))
        {
            writer.WriteStartObject();
            writer.WriteString("model", connection.Model.Trim());
            writer.WriteBoolean("stream", true);
            if (connection.Protocol == AiProtocol.Anthropic)
            {
                writer.WriteString("system", system);
                writer.WriteNumber("max_tokens", 8192);
                writer.WriteStartArray("messages");
                writer.WriteStartObject();
                writer.WriteString("role", "user");
                writer.WriteString("content", prompt);
                writer.WriteEndObject();
                writer.WriteEndArray();
            }
            else
            {
                writer.WriteString("instructions", system);
                writer.WriteString("input", prompt);
                writer.WriteBoolean("store", false);
            }
            writer.WriteEndObject();
        }
        return output.ToArray();
    }

    private static async Task<string> ReadEventsAsync(Stream stream, AiProtocol protocol, Action<string>? onDelta, CancellationToken token)
    {
        using var reader = new StreamReader(stream, new UTF8Encoding(false, true), detectEncodingFromByteOrderMarks: true, bufferSize: 4096, leaveOpen: true);
        var line = new StringBuilder();
        var data = new StringBuilder();
        var text = new StringBuilder();
        char[] buffer = new char[4096];
        bool complete = false;
        bool anthropicStopConfirmed = false;

        void Event()
        {
            token.ThrowIfCancellationRequested();
            if (data.Length == 0) return;
            string payload = data.ToString().TrimEnd('\n');
            data.Clear();
            if (payload == "[DONE]") return;
            using JsonDocument document = JsonDocument.Parse(payload);
            JsonElement root = document.RootElement;
            if (HasError(root)) throw new InvalidDataException("AI 服务报告生成错误；已有内容未修改。");
            string kind = StringProperty(root, "type") ?? "";
            string? piece = null;
            if (protocol == AiProtocol.Responses)
            {
                if (kind == "response.output_text.delta")
                    piece = StringProperty(root, "delta") ?? throw new InvalidDataException("AI 流式正文格式无效。");
                else if (kind == "response.completed")
                {
                    if (!TryProperty(root, "response", out JsonElement response)) throw new InvalidDataException("AI 完成事件缺少响应。");
                    string final = ParseFinal(protocol, response);
                    text.Clear();
                    text.Append(final);
                    complete = true;
                }
                else if (kind is "error" or "response.failed" or "response.incomplete" or "response.refusal.delta" or "response.refusal.done")
                    throw new InvalidDataException("AI 未完整生成内容；已有内容未修改。");
            }
            else
            {
                if (kind == "content_block_start" && TryProperty(root, "content_block", out JsonElement block)
                    && StringProperty(block, "type") == "text")
                    piece = StringProperty(block, "text") ?? throw new InvalidDataException("AI 流式正文格式无效。");
                else if (kind == "content_block_delta" && TryProperty(root, "delta", out JsonElement delta)
                    && StringProperty(delta, "type") == "text_delta")
                    piece = StringProperty(delta, "text") ?? throw new InvalidDataException("AI 流式正文格式无效。");
                else if (kind == "message_delta" && TryProperty(root, "delta", out JsonElement messageDelta))
                {
                    string? reason = StringProperty(messageDelta, "stop_reason");
                    if (reason is not null and not ("end_turn" or "stop_sequence"))
                        throw new InvalidDataException("AI 输出未完整结束；已有内容未修改。");
                    if (reason is "end_turn" or "stop_sequence") anthropicStopConfirmed = true;
                }
                else if (kind == "message_stop")
                {
                    if (!anthropicStopConfirmed) throw new InvalidDataException("AI 响应没有确认正常结束；已有内容未修改。");
                    complete = true;
                }
                else if (kind == "error") throw new InvalidDataException("AI 服务报告生成错误；已有内容未修改。");
            }
            if (!string.IsNullOrEmpty(piece))
            {
                if (text.Length > MaximumOutput - piece.Length) throw new InvalidDataException("AI 输出过长；已有内容未修改。");
                text.Append(piece);
                onDelta?.Invoke(piece);
                token.ThrowIfCancellationRequested();
            }
        }

        void Line()
        {
            if (line.Length > 0 && line[^1] == '\r') line.Length--;
            if (line.Length == 0) Event();
            else if (line.ToString().StartsWith("data:", StringComparison.Ordinal))
            {
                int start = line.Length > 5 && line[5] == ' ' ? 6 : 5;
                if (data.Length + line.Length - start + 1 > MaximumEvent) throw new InvalidDataException("AI 流式事件过大。");
                data.Append(line, start, line.Length - start);
                data.Append('\n');
            }
            line.Clear();
        }

        bool previousCr = false;
        while (!complete)
        {
            int count = await reader.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false);
            if (count == 0) { if (line.Length > 0) Line(); Event(); break; }
            for (int i = 0; i < count && !complete; i++)
            {
                char character = buffer[i];
                if (previousCr && character == '\n') { previousCr = false; continue; }
                previousCr = false;
                if (character == '\r') { Line(); previousCr = true; }
                else if (character == '\n') Line();
                else
                {
                    if (line.Length >= MaximumEvent) throw new InvalidDataException("AI 流式事件过大。");
                    line.Append(character);
                }
            }
        }
        token.ThrowIfCancellationRequested();
        if (!complete || string.IsNullOrWhiteSpace(text.ToString()))
            throw new InvalidDataException("AI 连接提前结束或没有返回文字；已有内容未修改。");
        return text.ToString();
    }

    private static string ParseFinal(AiProtocol protocol, JsonElement root)
    {
        if (HasError(root)) throw new InvalidDataException("AI 服务报告生成错误；已有内容未修改。");
        var pieces = new List<string>();
        if (protocol == AiProtocol.Responses)
        {
            string? status = StringProperty(root, "status");
            if (status != "completed") throw new InvalidDataException("AI 响应尚未完整结束。");
            if (TryProperty(root, "output", out JsonElement output) && output.ValueKind == JsonValueKind.Array)
                foreach (JsonElement item in output.EnumerateArray())
                    if (StringProperty(item, "type") == "message")
                    {
                        if (!TryProperty(item, "content", out JsonElement content) || content.ValueKind != JsonValueKind.Array)
                            throw new InvalidDataException("AI 消息正文格式无效。");
                        string? itemStatus = StringProperty(item, "status");
                        if (itemStatus is not (null or "completed")) throw new InvalidDataException("AI 消息未完整结束。");
                        foreach (JsonElement entry in content.EnumerateArray())
                            if (StringProperty(entry, "type") == "output_text")
                                pieces.Add(StringProperty(entry, "text") ?? throw new InvalidDataException("AI 返回的正文格式无效。"));
                            else if (StringProperty(entry, "type") == "refusal") throw new InvalidDataException("AI 服务拒绝了请求。");
                    }
        }
        else
        {
            string? reason = StringProperty(root, "stop_reason");
            if (reason is not ("end_turn" or "stop_sequence")) throw new InvalidDataException("AI 输出未完整结束。");
            if (TryProperty(root, "content", out JsonElement content) && content.ValueKind == JsonValueKind.Array)
                foreach (JsonElement entry in content.EnumerateArray())
                    if (StringProperty(entry, "type") == "text")
                        pieces.Add(StringProperty(entry, "text") ?? throw new InvalidDataException("AI 返回的正文格式无效。"));
        }
        string result = string.Join("\n", pieces);
        if (string.IsNullOrWhiteSpace(result) || result.Length > MaximumOutput) throw new InvalidDataException("AI 未返回有效正文。");
        return result;
    }

    private static bool TryProperty(JsonElement value, string name, out JsonElement property)
    {
        if (value.ValueKind == JsonValueKind.Object) return value.TryGetProperty(name, out property);
        property = default;
        return false;
    }
    private static string? StringProperty(JsonElement value, string name)
        => TryProperty(value, name, out JsonElement property) && property.ValueKind == JsonValueKind.String ? property.GetString() : null;
    private static bool HasError(JsonElement value)
        => TryProperty(value, "error", out JsonElement error) && error.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined);

    private static async Task<byte[]> ReadBoundedAsync(Stream stream, int maximum, CancellationToken token)
    {
        using var output = new MemoryStream();
        byte[] buffer = new byte[16 * 1024];
        int count;
        while ((count = await stream.ReadAsync(buffer, token).ConfigureAwait(false)) > 0)
        {
            if (output.Length + count > maximum) throw new InvalidDataException("AI 响应过大。");
            output.Write(buffer, 0, count);
        }
        return output.ToArray();
    }
}
