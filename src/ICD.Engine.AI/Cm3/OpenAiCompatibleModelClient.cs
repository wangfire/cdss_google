using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using ICD.Engine.Application.Cm3.Options;
using ICD.Engine.Domain.Cm3.Models;

namespace ICD.Engine.AI.Cm3;

/// <summary>
/// OpenAI 协议兼容的本地/院内私有模型客户端（原生支持 Ollama http://127.0.0.1:11434 与 /v1/chat/completions）。
/// 安全红线（V1.0 §10）：
/// - AllowExternalEndpoint=false（默认）时严格阻断任何非 loopback / 非 RFC1918 私网地址；
/// - 内置并发限流、超时、有限重试与简单熔断，异常统一映射为标准 Cm3DegradeReason；
/// - 严禁在异常或错误类别中携带病历原文、Prompt 原文或模型原始文本。
/// </summary>
public sealed class OpenAiCompatibleModelClient : IPrivateModelClient, IDisposable
{
    private const int CircuitFailureThreshold = 3;
    private static readonly TimeSpan CircuitOpenDuration = TimeSpan.FromSeconds(30);

    private readonly Cm3AiOptions _options;
    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly SemaphoreSlim _concurrencyGate;
    private readonly object _circuitLock = new();
    private int _consecutiveFailures;
    private DateTimeOffset _circuitOpenUntil = DateTimeOffset.MinValue;

    public bool IsEnabled => _options.Enabled;
    public string ModelName => _options.Model;

    public OpenAiCompatibleModelClient(Cm3AiOptions options, HttpClient? httpClient = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _ownsHttpClient = httpClient is null;
        _httpClient = httpClient ?? new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        _concurrencyGate = new SemaphoreSlim(Math.Max(1, _options.MaxConcurrency));
    }

    public async Task<Cm3PrivateModelResponse> CompleteAsync(Cm3PrivateModelRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (!_options.Enabled)
            return new Cm3PrivateModelResponse(false, null, Cm3DegradeReason.EndpointUnavailable, "AiDisabled");

        if (!TryBuildChatCompletionsUri(_options.Endpoint, out var targetUri, out var endpointError))
            return new Cm3PrivateModelResponse(false, null, Cm3DegradeReason.EndpointUnavailable, endpointError);

        if (!_options.AllowExternalEndpoint && !IsPrivateOrLoopbackHost(targetUri!))
            return new Cm3PrivateModelResponse(false, null, Cm3DegradeReason.EndpointUnavailable, "ExternalEndpointBlockedByPrivacyPolicy");

        if (IsCircuitOpen())
            return new Cm3PrivateModelResponse(false, null, Cm3DegradeReason.CircuitOpen, "CircuitOpen");

        if (!await _concurrencyGate.WaitAsync(0, ct).ConfigureAwait(false))
            return new Cm3PrivateModelResponse(false, null, Cm3DegradeReason.ConcurrencyRejected, "MaxConcurrencyReached");

        var sw = Stopwatch.StartNew();
        try
        {
            var maxAttempts = Math.Max(1, 1 + Math.Max(0, _options.MaxRetries));
            Cm3PrivateModelResponse? lastFailure = null;

            for (var attempt = 1; attempt <= maxAttempts; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                lastFailure = await SendOnceAsync(targetUri!, request, sw, ct).ConfigureAwait(false);
                if (lastFailure.Success)
                {
                    RecordSuccess();
                    return lastFailure;
                }

                // 不可重试错误直接返回
                if (lastFailure.FailureReason is Cm3DegradeReason.InvalidSchema or Cm3DegradeReason.ConcurrencyRejected)
                    return lastFailure;
            }

            RecordFailure();
            return lastFailure ?? new Cm3PrivateModelResponse(
                false, null, Cm3DegradeReason.EndpointUnavailable, "UnknownModelError", ElapsedMs: sw.ElapsedMilliseconds);
        }
        finally
        {
            _concurrencyGate.Release();
        }
    }

    private async Task<Cm3PrivateModelResponse> SendOnceAsync(
        Uri targetUri,
        Cm3PrivateModelRequest request,
        Stopwatch sw,
        CancellationToken ct)
    {
        var timeoutSec = Math.Clamp(_options.TimeoutSeconds, 1, 300);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(timeoutSec));

        try
        {
            var payload = new Dictionary<string, object?>
            {
                ["model"] = _options.Model,
                ["temperature"] = request.Temperature,
                ["max_tokens"] = 4096,
                ["stream"] = false,
                ["messages"] = new object[]
                {
                    new { role = "system", content = request.SystemPrompt },
                    new { role = "user", content = request.UserPrompt }
                }
            };
            // Ollama 本地端点启用 30m 权重热保活，避免闲置几分钟卸载模型导致长文冷重载超时
            if (targetUri.Port == 11434)
                payload["keep_alive"] = "30m";
            if (request.JsonSchema.HasValue && !string.IsNullOrWhiteSpace(request.JsonSchemaName))
            {
                payload["response_format"] = new
                {
                    type = "json_schema",
                    json_schema = new
                    {
                        name = request.JsonSchemaName,
                        strict = true,
                        schema = request.JsonSchema.Value
                    }
                };
            }
            else if (request.RequireJsonObject)
            {
                payload["response_format"] = new { type = "json_object" };
            }

            using var httpReq = new HttpRequestMessage(HttpMethod.Post, targetUri)
            {
                Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
            };

            using var httpResp = await _httpClient.SendAsync(httpReq, timeoutCts.Token).ConfigureAwait(false);
            if ((int)httpResp.StatusCode == 400 && request.JsonSchema.HasValue && request.RequireJsonObject)
            {
                // 兼容不支持 json_schema 的旧版 OpenAI 网关：自动降级为 json_object 重发一次
                payload["response_format"] = new { type = "json_object" };
                using var fallbackReq = new HttpRequestMessage(HttpMethod.Post, targetUri)
                {
                    Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
                };
                using var fallbackResp = await _httpClient.SendAsync(fallbackReq, timeoutCts.Token).ConfigureAwait(false);
                return await ParseHttpResponseAsync(fallbackResp, sw, timeoutCts.Token).ConfigureAwait(false);
            }

            return await ParseHttpResponseAsync(httpResp, sw, timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new Cm3PrivateModelResponse(
                false, null, Cm3DegradeReason.Timeout, "ModelTimeout", ElapsedMs: sw.ElapsedMilliseconds);
        }
        catch (HttpRequestException)
        {
            return new Cm3PrivateModelResponse(
                false, null, Cm3DegradeReason.EndpointUnavailable, "HttpTransportError", ElapsedMs: sw.ElapsedMilliseconds);
        }
        catch (JsonException)
        {
            return new Cm3PrivateModelResponse(
                false, null, Cm3DegradeReason.InvalidSchema, "EnvelopeJsonMalformed", ElapsedMs: sw.ElapsedMilliseconds);
        }
    }

    private static async Task<Cm3PrivateModelResponse> ParseHttpResponseAsync(
        HttpResponseMessage httpResp,
        Stopwatch sw,
        CancellationToken ct)
    {
        if (!httpResp.IsSuccessStatusCode)
        {
            var statusCode = (int)httpResp.StatusCode;
            return new Cm3PrivateModelResponse(
                false, null, Cm3DegradeReason.EndpointUnavailable,
                $"HttpStatus_{statusCode}", ElapsedMs: sw.ElapsedMilliseconds);
        }

        var rawJson = await httpResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(rawJson);
        if (!doc.RootElement.TryGetProperty("choices", out var choices) ||
            choices.ValueKind != JsonValueKind.Array ||
            choices.GetArrayLength() == 0)
        {
            return new Cm3PrivateModelResponse(
                false, null, Cm3DegradeReason.InvalidSchema,
                "MissingChoices", ElapsedMs: sw.ElapsedMilliseconds);
        }

        var firstChoice = choices[0];
        if (!firstChoice.TryGetProperty("message", out var message) ||
            !message.TryGetProperty("content", out var contentElem) ||
            contentElem.ValueKind != JsonValueKind.String)
        {
            return new Cm3PrivateModelResponse(
                false, null, Cm3DegradeReason.InvalidSchema,
                "MissingMessageContent", ElapsedMs: sw.ElapsedMilliseconds);
        }

        var promptTokens = 0;
        var completionTokens = 0;
        if (doc.RootElement.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
        {
            if (usage.TryGetProperty("prompt_tokens", out var pt) && pt.TryGetInt32(out var pVal)) promptTokens = pVal;
            if (usage.TryGetProperty("completion_tokens", out var ctElem) && ctElem.TryGetInt32(out var cVal)) completionTokens = cVal;
        }

        return new Cm3PrivateModelResponse(
            Success: true,
            Content: contentElem.GetString(),
            PromptTokens: promptTokens,
            CompletionTokens: completionTokens,
            ElapsedMs: sw.ElapsedMilliseconds);
    }

    internal static bool TryBuildChatCompletionsUri(string? endpoint, out Uri? uri, out string errorCategory)
    {
        uri = null;
        errorCategory = string.Empty;
        if (string.IsNullOrWhiteSpace(endpoint))
        {
            errorCategory = "EmptyEndpoint";
            return false;
        }

        var trimmed = endpoint.Trim().TrimEnd('/');
        string fullUrl;
        if (trimmed.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
            fullUrl = trimmed;
        else if (trimmed.EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
            fullUrl = trimmed + "/chat/completions";
        else
            fullUrl = trimmed + "/v1/chat/completions";

        if (!Uri.TryCreate(fullUrl, UriKind.Absolute, out var parsed) ||
            (parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps))
        {
            errorCategory = "InvalidEndpointUri";
            return false;
        }

        uri = parsed;
        return true;
    }

    internal static bool IsPrivateOrLoopbackHost(Uri uri)
    {
        var host = uri.Host;
        if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".local", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".internal", StringComparison.OrdinalIgnoreCase))
            return true;

        if (!IPAddress.TryParse(host, out var ip))
            return false;

        if (IPAddress.IsLoopback(ip)) return true;

        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            var bytes = ip.GetAddressBytes();
            // 10.0.0.0/8, 172.16.0.0/12, 192.168.0.0/16, 169.254.0.0/16
            if (bytes[0] == 10) return true;
            if (bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31) return true;
            if (bytes[0] == 192 && bytes[1] == 168) return true;
            if (bytes[0] == 169 && bytes[1] == 254) return true;
            return false;
        }

        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            return ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ip.IsIPv6UniqueLocal;
        }

        return false;
    }

    private bool IsCircuitOpen()
    {
        lock (_circuitLock)
        {
            return DateTimeOffset.UtcNow < _circuitOpenUntil;
        }
    }

    private void RecordSuccess()
    {
        lock (_circuitLock)
        {
            _consecutiveFailures = 0;
            _circuitOpenUntil = DateTimeOffset.MinValue;
        }
    }

    private void RecordFailure()
    {
        lock (_circuitLock)
        {
            _consecutiveFailures++;
            if (_consecutiveFailures >= CircuitFailureThreshold)
            {
                _circuitOpenUntil = DateTimeOffset.UtcNow.Add(CircuitOpenDuration);
            }
        }
    }

    public void Dispose()
    {
        _concurrencyGate.Dispose();
        if (_ownsHttpClient) _httpClient.Dispose();
    }
}
