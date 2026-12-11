using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using RackAgent.Models;

namespace RackAgent.Services;

/// <summary>拉取模型清单失败时的可读错误。</summary>
public sealed class ModelCatalogException : Exception
{
    public ModelCatalogException(
        string message,
        HttpStatusCode? statusCode = null,
        string? requestUri = null,
        Exception? inner = null)
        : base(message, inner)
    {
        StatusCode = statusCode;
        RequestUri = requestUri;
    }

    public HttpStatusCode? StatusCode { get; }

    public string? RequestUri { get; }
}

public interface IModelCatalogService
{
    /// <summary>用 Base URL + 凭证拉取上游服务的模型清单（<c>GET {base}/models</c>）。</summary>
    Task<IReadOnlyList<ModelCatalogEntry>> ListModelsAsync(
        string apiKey,
        string baseUrl,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// 只依赖 OpenAI 协议里最通用的 <c>GET {base}/models</c>：OpenAI、Azure AI Foundry、
/// Ollama、vLLM、LiteLLM 等均实现该接口。解析对未知字段保持宽松。
/// </summary>
public sealed class ModelCatalogService : IModelCatalogService, IDisposable
{
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(20);

    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;

    public ModelCatalogService()
        : this(new HttpClient(), ownsHttpClient: true)
    {
        _httpClient.Timeout = RequestTimeout;
    }

    /// <param name="ownsHttpClient">为 true 时由本实例负责释放传入的客户端。</param>
    public ModelCatalogService(HttpClient httpClient, bool ownsHttpClient = false)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _ownsHttpClient = ownsHttpClient;
    }

    public async Task<IReadOnlyList<ModelCatalogEntry>> ListModelsAsync(
        string apiKey,
        string baseUrl,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            throw new ModelCatalogException("请先填写 Base URL，例如 https://api.openai.com/v1。");
        }

        var requestUri = BuildModelsUri(baseUrl, out var buildError);
        if (requestUri is null)
        {
            throw new ModelCatalogException(buildError ?? "Base URL 无效。");
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, requestUri);
        if (!string.IsNullOrWhiteSpace(apiKey))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey.Trim());
        }

        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        HttpResponseMessage response;
        try
        {
            response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            throw new ModelCatalogException(
                $"无法连接 {requestUri.Host}，请检查 Base URL、网络与代理设置。", null, requestUri.ToString(), ex);
        }

        using (response)
        {
            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                throw BuildStatusException(response.StatusCode, requestUri, body);
            }

            return ParseModels(body, response.StatusCode, requestUri);
        }
    }

    /// <summary>把 Base URL 拼成 <c>{base}/models</c>；容忍结尾斜杠与已包含 /models 的地址。</summary>
    private static Uri? BuildModelsUri(string baseUrl, out string? error)
    {
        error = null;
        var trimmed = baseUrl.Trim().TrimEnd('/');
        var candidate = trimmed.EndsWith("/models", StringComparison.OrdinalIgnoreCase)
            ? trimmed
            : trimmed + "/models";

        if (!Uri.TryCreate(candidate, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            error = "Base URL 无效，请输入完整地址（例如 https://api.openai.com/v1）。";
            return null;
        }

        return uri;
    }

    private static ModelCatalogException BuildStatusException(
        HttpStatusCode statusCode,
        Uri requestUri,
        string body) => statusCode switch
    {
        HttpStatusCode.Unauthorized => new ModelCatalogException(
            $"凭证无效或已过期（HTTP 401，{requestUri}）。请重新生成 API Key。", statusCode, requestUri.ToString()),
        HttpStatusCode.Forbidden => new ModelCatalogException(
            $"该凭证无权访问该服务（HTTP 403，{requestUri}）。请确认 Key 的权限范围。", statusCode, requestUri.ToString()),
        HttpStatusCode.NotFound => new ModelCatalogException(
            $"该地址不支持 /models（HTTP 404，{requestUri}）。请确认 Base URL 指向上游服务的根地址，例如 https://api.openai.com/v1。",
            statusCode, requestUri.ToString()),
        HttpStatusCode.TooManyRequests => new ModelCatalogException(
            $"请求过于频繁，已触发限速（HTTP 429）。请稍后重试。", statusCode, requestUri.ToString()),
        _ => new ModelCatalogException(
            $"获取模型列表失败（HTTP {(int)statusCode}，{requestUri}）：{Snippet(body)}", statusCode, requestUri.ToString()),
    };

    private static string Snippet(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return "无响应内容";
        }

        var text = body.Trim().ReplaceLineEndings(" ").Replace("\"", "'");
        return text.Length <= 160 ? text : text[..160] + "…";
    }

    /// <summary>
    /// 宽松解析：支持 <c>{"data":[...]}</c>（OpenAI 标准）、<c>{"models":[...]}</c>（Ollama 风格）
    /// 和根数组；字段缺失时按“可用”处理。响应不是 JSON 时给出带内容片段的错误，
    /// 而不是把 <c>JsonException</c> 直接抛给用户。
    /// </summary>
    internal static IReadOnlyList<ModelCatalogEntry> ParseModels(string json, HttpStatusCode statusCode, Uri requestUri)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json);
        }
        catch (JsonException)
        {
            throw new ModelCatalogException(
                $"该地址返回的不是 JSON（HTTP {(int)statusCode}，{requestUri}）：{Snippet(json)}。" +
                "请确认 Base URL 指向模型服务的根地址，例如 https://api.openai.com/v1。",
                statusCode, requestUri.ToString());
        }

        using (document)
        {
            var models = new List<ModelCatalogEntry>();

            foreach (var item in EnumerateModelItems(document.RootElement))
            {
                if (item.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                // OpenAI / 多数网关用 id；Codex 形状（CC Switch 等）用 slug。
                var id = ReadString(item, "id") ?? ReadString(item, "slug");
                if (string.IsNullOrWhiteSpace(id))
                {
                    continue;
                }

                // 只保留可被模型选择器展示的条目；缺失字段时按“可用”处理，避免漏模型。
                if (item.TryGetProperty("model_picker_enabled", out var picker) &&
                    picker.ValueKind == JsonValueKind.False)
                {
                    continue;
                }

                if (item.TryGetProperty("supported_in_api", out var supported) &&
                    supported.ValueKind == JsonValueKind.False)
                {
                    continue;
                }

                var hasCapabilities = item.TryGetProperty("capabilities", out var capabilities) &&
                                      capabilities.ValueKind == JsonValueKind.Object;

                if (hasCapabilities)
                {
                    var type = ReadString(capabilities, "type");
                    if (!string.IsNullOrWhiteSpace(type) &&
                        !string.Equals(type, "chat", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                }

                int? maxOutputTokens = null;
                bool? supportsTools = null;

                if (hasCapabilities)
                {
                    if (capabilities.TryGetProperty("limits", out var limits) &&
                        limits.ValueKind == JsonValueKind.Object)
                    {
                        maxOutputTokens = ReadInt(limits, "max_output_tokens");
                    }

                    if (capabilities.TryGetProperty("supports", out var supports) &&
                        supports.ValueKind == JsonValueKind.Object)
                    {
                        supportsTools = ReadBool(supports, "tool_calls");
                    }
                }

                var displayName = ReadString(item, "name") ?? ReadString(item, "display_name");
                models.Add(new ModelCatalogEntry(
                    id.Trim(),
                    string.IsNullOrWhiteSpace(displayName) ? null : displayName.Trim(),
                    maxOutputTokens,
                    supportsTools));
            }

            return models
                .GroupBy(model => model.Id, StringComparer.OrdinalIgnoreCase)
                .Select(group => group.First())
                .OrderBy(model => model.Id, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
    }

    private static IEnumerable<JsonElement> EnumerateModelItems(JsonElement root)
    {
        if (root.ValueKind == JsonValueKind.Array)
        {
            return root.EnumerateArray().ToList();
        }

        if (root.ValueKind != JsonValueKind.Object)
        {
            return Array.Empty<JsonElement>();
        }

        if (root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
        {
            return data.EnumerateArray().ToList();
        }

        if (root.TryGetProperty("models", out var models) && models.ValueKind == JsonValueKind.Array)
        {
            return models.EnumerateArray().ToList();
        }

        return Array.Empty<JsonElement>();
    }

    private static string? ReadString(JsonElement element, string propertyName) =>
        element.TryGetProperty(propertyName, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static int? ReadInt(JsonElement element, string propertyName) =>
        element.TryGetProperty(propertyName, out var value) &&
        value.ValueKind == JsonValueKind.Number &&
        value.TryGetInt32(out var number)
            ? number
            : null;

    private static bool? ReadBool(JsonElement element, string propertyName) =>
        element.TryGetProperty(propertyName, out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? value.GetBoolean()
            : null;

    public void Dispose()
    {
        if (_ownsHttpClient)
        {
            _httpClient.Dispose();
        }
    }
}
