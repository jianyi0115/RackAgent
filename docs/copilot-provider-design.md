# GitHub Copilot 模型接入设计

> 目标：在现有「模型提供商」配置体系中增加 **GitHub Copilot** 这一种提供商类型，使用户可以把自己的 Copilot 订阅当作模型来源，与 OpenAI 兼容提供商并列选择、并列设为默认模型。
>
> ⚠️ **2026-12 更新：路线 B 已失效。** GitHub 官方文档确认 GitHub Models 于 **2026-07-30 整体下线**（playground、模型目录、推理 API、BYOK 全部停止）。`models.github.ai` 现在对任意路径返回 `200 text/plain "OK"`，因此原来「获取模型」会报 `'O' is an invalid start of value`。代码已改为通用 `GET {base}/models` 实现并移除该类型。**若仍要接入 GitHub 体系，只剩路线 A（自建网关）和路线 C（Copilot 内部接口）。**
>
> 状态：路线 B（GitHub Models）已下线；路线 C（Copilot 内部接口）未纳入本期，保留备档。
> 已确认：只做 PAT 粘贴登录，不接 Device Flow；温度保持全局生效（仅用 `SupportsTemperature` 抑制）。
> 已交付：T1 / T2 / T4 / T5（通用抽象 + 模型清单拉取）；T7 因服务下线而移除；T3 未实现。

---

## 1. 背景与目标

### 1.1 现状

当前 `AgentFactory` 只认识一种接入方式：

```csharp
IChatClient chatClient = new OpenAIClient(
        new ApiKeyCredential(apiKey),
        new OpenAIClientOptions { Endpoint = endpoint })
    .GetChatClient(model.Id)
    .AsIChatClient();
```

即「一个 Base URL + 一个 API Key + 标准 OpenAI 协议」。GitHub Copilot 恰好也是 OpenAI 协议（`POST {base}/chat/completions`），但**认证方式完全不同**：

| 维度 | OpenAI 兼容提供商 | GitHub Copilot |
|---|---|---|
| 长期凭证 | 服务商 API Key | **GitHub Token**（PAT / OAuth） |
| 实际请求凭证 | 同 API Key | **短期 Copilot Token**（约 20~30 分钟过期） |
| 获取方式 | 无 | `GET https://api.github.com/copilot_internal/v2/token` 兑换 |
| 请求头 | `Authorization` | `Authorization` + 6~8 个 Copilot 专有请求头 |
| Base URL | 用户填写 | 由套餐决定，且**兑换响应会回传** `endpoints.api` |
| 模型清单 | 用户手填 | 有 `GET {base}/models` 接口，带能力元数据 |

### 1.2 目标

1. 配置层面：`ModelProviderConfig` 增加提供商类型，Copilot 与 OpenAI 兼容提供商可共存，默认模型选择逻辑不变。
2. 运行层面：`AgentFactory` 按类型分派，Copilot 提供商自动完成「GitHub Token → Copilot Token」兑换、缓存、提前刷新、注入专有请求头。
3. 界面层面：模型提供商卡片增加类型选择；Copilot 类型下把「API Key」改为「GitHub Token」，并提供「验证并获取模型」一键拉取可用模型。
4. 兼容层面：现有 `settings.json` / `appsettings.json` 无需改动即可继续工作（默认类型 = OpenAI 兼容）。

### 1.3 非目标（本期不做）

- Copilot 的 OAuth Device Flow 登录（设计见 §4.2，**已确认不纳入 v1**）。
- 图像输入（`Copilot-Vision-Request`）、Embeddings、`/responses` 接口。
- 多账号 / 组织策略（Enterprise 策略校验）适配。
- 使用量 / 配额展示（`copilot_internal/user`）。

---

## 2. 方案总览

```
                      ┌──────────────────────────────────────────┐
                      │  ModelProviderConfig.Kind                │
                      │   "openai-compatible" | "github-copilot" │
                      └───────────────┬──────────────────────────┘
                                      │
                            AgentFactory.CreateAsync
                                      │
                    ┌─────────────────┴──────────────────┐
                    ▼                                    ▼
        IChatClientFactory (Kind=OpenAI)      IChatClientFactory (Kind=Copilot)
        OpenAICompatibleChatClientFactory     CopilotChatClientFactory
                    │                                    │
                    │                                    ├─ CopilotApiClient  ──▶ api.github.com/copilot_internal/v2/token
                    │                                    ├─ CopilotTokenCache ──▶ （内存，按 GitHub Token 哈希分桶）
                    │                                    ├─ CopilotTokenProvider : AuthenticationTokenProvider
                    │                                    └─ CopilotRequestHeaderPolicy : PipelinePolicy
                    ▼                                    ▼
             OpenAIClient(ApiKeyCredential)      OpenAIClient(BearerTokenPolicy, options+headers)
                    └─────────────────┬──────────────────┘
                                      ▼
                          IChatClient ──▶ AsAIAgent(tools, instructions)
```

要点：**Copilot 复用 OpenAI SDK 的传输层**，只替换「认证策略」与「请求头」。这样工具调用、流式、会话序列化、`ConfirmingAIFunction` 全部零改动。

---

## 3. 关键设计决策

| # | 决策点 | 选择 | 理由 |
|---|---|---|---|
| D1 | 如何区分提供商类型 | `ModelProviderConfig.Kind`（字符串常量 + 容错解析） | 比独立 `CopilotProviders` 列表改动小；未知值可降级 |
| D2 | 认证入口 | **粘贴 GitHub Token（PAT）** | 无第三方 OAuth App 依赖、无回调/轮询、离线可复现 |
| D3 | 短期令牌管理 | `AuthenticationTokenProvider` + `BearerTokenPolicy` | SCM 1.17 内建缓存与按 `RefreshOn` 提前刷新，无需自建定时器 |
| D4 | 请求头注入 | `PipelinePolicy` + `PipelinePosition.BeforeTransport` | 最后执行，确保覆盖 SDK 默认 `User-Agent` |
| D5 | 客户端构造 | `OpenAIClient(AuthenticationPolicy, OpenAIClientOptions)` | 官方支持的认证注入点，不 hack `ApiKeyCredential` |
| D6 | 模型清单 | 手动填写 + 「验证并获取模型」自动填充 | 保留离线/自定义能力，同时降低手抄模型名的心智负担 |
| D7 | 模型能力 | `ModelConfig` 增加可空能力字段 | 解决推理模型不接受 `temperature` 的 400 问题 |
| D8 | 凭证存储 | 复用 `ICredentialStore`（DPAPI，按 providerId 存 GitHub Token） | 零迁移成本；切换类型时清空该槽位避免语义错配 |
| D9 | 抽象位置 | 新接口 `IChatClientFactory`，实现类留在 `RackAgent/Services/Copilot/` | 不新增程序集，不搬动 `RackAgent.Models` |

### 3.1 为什么不用「把 Copilot Token 塞进 ApiKeyCredential」

`ApiKeyCredential` 是构造期快照，Copilot Token 约 20 分钟过期，过期后必须重建整个 `OpenAIClient` 与 `AIAgent`（会丢 `AgentSession` 之外的一切句柄）。`AuthenticationTokenProvider` + `BearerTokenPolicy` 由 SDK 负责「取令牌 → 缓存 → 到期前重新取」，是唯一不需要自建刷新循环的方案。

### 3.2 为什么不直接把 Base URL 指到 `api.githubcopilot.com` 就完事

单纯改 Base URL 会失败于两点：Bearer 是 GitHub Token 而非 Copilot Token；缺少 `Copilot-Integration-Id` / `Editor-Version` 等请求头时服务端直接 400/401。所以必须做「兑换 + 头部注入」。

---

## 4. 认证设计

### 4.1 令牌兑换（v1，已选定）

```
GET https://api.github.com/copilot_internal/v2/token
Authorization: token <GitHubToken>
Accept: application/json
editor-version: vscode/1.104.3
editor-plugin-version: copilot-chat/0.26.7
user-agent: GitHubCopilotChat/0.26.7
x-github-api-version: 2025-04-01
```

响应：

```json
{
  "token": "eyJhbGciOiJS...",
  "expires_at": 1733861400,
  "refresh_in": 1200,
  "endpoints": { "api": "https://api.githubcopilot.com" }
}
```

- `refresh_in` 是相对秒数（约 1200s），`expires_at` 是 Unix 秒。
- `endpoints.api` **存在时优先**于配置里的 `BaseUrl`（GitHub 对部分账号迁移过入口）。企业/商业版也可由用户在 Base URL 里显式指定。
- 兑换失败的常见结果见 §10。

**GitHub Token 获取方式**（写入 UI 帮助文案）：

1. 推荐 classic PAT，勾选 `read:user`；
2. 或复用本机已登录的 `gh` CLI：`gh auth token`；
3. 细粒度 PAT（fine-grained）在 `copilot_internal` 上普遍不可用，需在文档中明确提示。

### 4.2 Device Flow（已确认不纳入 v1，仅备档）

`POST https://github.com/login/device/code` → 展示 `user_code` → 轮询 `POST https://github.com/login/oauth/access_token`（`grant_type=urn:ietf:params:oauth:grant-type:device_code`，间隔 `interval+1` 秒）→ 得到 `access_token` 后走 §4.1。

不放进 v1 的原因：

- 必须内置一个 GitHub OAuth App 的 `client_id`；第三方（VS Code / 各 CLI 工具）的 `client_id` 属于他人应用身份，不宜长期借用；
- 需要额外的浏览器跳转、取消、超时 UI，成本约 +1 人日；
- PAT 已经能覆盖 100% 的功能验证。

### 4.3 令牌生命周期

```
第一次请求 ──▶ CopilotTokenProvider.GetTokenAsync
                ├─ CopilotTokenCache 命中（key = SHA256(GitHubToken)+baseUrl，未到 refreshOn）→ 直接返回
                └─ 未命中 → CopilotApiClient.ExchangeAsync → 写缓存
              ──▶ AuthenticationToken(token, "Bearer", expiresOn, refreshOn)
              ──▶ BearerTokenPolicy 缓存，直到 refreshOn 前不再调用 Provider
```

- 缓存里保存**服务端原值**（`expires_at` / `refresh_in`）；60 秒安全边界只在 `CopilotTokenProvider` 构造 `AuthenticationToken` 时统一扣减一次，`refreshOn = 兑换时刻 + refresh_in - 60s`，`expiresOn = expires_at - 60s`。
- 缓存为**进程内单例**，按 `SHA256(GitHubToken) + baseUrl` 分桶，**永不落盘**，且不以明文 Token 作字典 key。
- 并发用 `SemaphoreSlim(1,1)` per bucket，避免设置窗口连续保存触发多次兑换。
- `GetToken`（同步重载）用 `GetTokenAsync(...).GetAwaiter().GetResult()` 实现：热路径走异步策略，同步分支只作兜底。

---

## 5. 请求头设计

`CopilotRequestHeaderPolicy` 在 `BeforeTransport` 位置设置：

| Header | 值 | 说明 |
|---|---|---|
| `Authorization` | `Bearer <CopilotToken>` | 由 `BearerTokenPolicy` 设置，本策略不碰 |
| `Copilot-Integration-Id` | `vscode-chat` | 服务端白名单值，可配置 |
| `Editor-Version` | `vscode/1.104.3` | 可配置 |
| `Editor-Plugin-Version` | `copilot-chat/0.26.7` | 可配置 |
| `User-Agent` | `GitHubCopilotChat/0.26.7` | 放在 BeforeTransport 以确保覆盖 SDK 默认值 |
| `X-GitHub-Api-Version` | `2025-04-01` | 可配置 |
| `OpenAI-Intent` | `conversation-panel` | 固定值 |
| `X-Initiator` | `user` | 固定值，见下 |
| `X-Request-Id` | 每次请求新 GUID | 在策略内生成 |
| `Content-Type` | `application/json` | SDK 已设置 |

**关于 `X-Initiator`**：理论上应在「请求含 assistant/tool 消息」时为 `agent`，但判断它需要读取并缓冲请求体（`PipelineMessage.Request.Content`），代价与出错风险都高。本轮固定 `user`：它只影响服务端的用量归类，不影响鉴权与结果。若后续要做精确归类，改为在 `IChatClient` 装饰器层根据 `IEnumerable<ChatMessage>` 计算并写入 `RequestOptions` 属性袋。

**关于 `User-Agent` 覆盖**：`PipelineRequestHeaders.Set` 会在请求级设值，优先于 `HttpClient.DefaultRequestHeaders`。若实测被传输层覆盖，退路是自建 `HttpClient` + `HttpClientPipelineTransport` 并把默认头挂在 `HttpClient` 上。

---

## 6. 数据模型变更

### 6.1 新增枚举（`RackAgent/Models/ProviderKind.cs`）

```csharp
public enum ProviderKind
{
    OpenAICompatible = 0,
    GitHubCopilot = 1,
}

public static class ProviderKinds
{
    public const string OpenAiCompatible = "openai-compatible";
    public const string GitHubCopilot = "github-copilot";

    public static ProviderKind Parse(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        GitHubCopilot => ProviderKind.GitHubCopilot,
        _ => ProviderKind.OpenAICompatible,   // 未知值降级，不抛异常
    };

    public static string ToWireValue(ProviderKind kind) => kind switch
    {
        ProviderKind.GitHubCopilot => GitHubCopilot,
        _ => OpenAiCompatible,
    };
}
```

> **为什么 `Kind` 存 `string` 而不是直接存枚举**：`SettingsStore.Load` 里 `JsonSerializer.Deserialize` 遇到未知枚举字符串会抛异常，随后被 `catch` 吞掉并整体回退到默认设置 —— 等于用户配置被静默清空。字符串 + `Parse` 容错可以避免这个坑。

### 6.2 `ModelProviderConfig`（改）

```csharp
public sealed class ModelProviderConfig
{
    public required string Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string BaseUrl { get; set; } = string.Empty;
    public List<ModelConfig> Models { get; set; } = new();

    // 新增：提供商类型，缺省 = OpenAI 兼容
    public string Kind { get; set; } = ProviderKinds.OpenAiCompatible;

    // 新增：仅 Copilot 使用，可空；为 null 时使用代码内默认值
    public CopilotProviderOptions? Copilot { get; set; }

    public ProviderKind KindValue => ProviderKinds.Parse(Kind);

    public ModelProviderConfig Clone() => new() { /* 复制上述全部字段，Copilot?.Clone() */ };
}
```

### 6.3 `CopilotProviderOptions`（新增）

```csharp
public sealed class CopilotProviderOptions
{
    public string IntegrationId { get; set; } = "vscode-chat";
    public string EditorVersion { get; set; } = "vscode/1.104.3";
    public string EditorPluginVersion { get; set; } = "copilot-chat/0.26.7";
    public string UserAgent { get; set; } = "GitHubCopilotChat/0.26.7";
    public string GitHubApiVersion { get; set; } = "2025-04-01";
    public CopilotProviderOptions Clone() => (CopilotProviderOptions)MemberwiseClone();
}
```

存在意义：GitHub 调整白名单/版本号时，用户改 `settings.json` 即可自救，不必等新版本。

### 6.4 `ModelConfig`（改）

```csharp
public sealed class ModelConfig
{
    public required string Id { get; set; }
    public string? DisplayName { get; set; }

    // 新增：能力覆盖，全部可空，null = 按服务端元数据/启发式判定
    public int? MaxOutputTokens { get; set; }
    public bool? SupportsTemperature { get; set; }
    public bool? SupportsTools { get; set; }

    public ModelConfig Clone() => /* 复制 */;
}
```

「验证并获取模型」时用 `/models` 的 `capabilities` 自动填充这些字段；手填模型时保持 `null`，由 `ModelCapabilities` 兜底判定。

### 6.5 `AppSettings`

`Clone()` 已按字段展开，需同步补 `Kind` / `Copilot` / 新增模型字段，避免保存时静默丢弃。

---

## 7. 组件设计

### 7.1 新增/修改文件清单

| 文件 | 动作 | 职责 |
|---|---|---|
| `RackAgent/Models/ProviderKind.cs` | 新增 | 枚举 + 字符串常量 + 容错解析 |
| `RackAgent/Models/CopilotProviderOptions.cs` | 新增 | 请求头可配置项 |
| `RackAgent/Models/CopilotModelInfo.cs` | 新增 | `/models` 响应的内部 DTO |
| `RackAgent/Models/ModelProviderConfig.cs` | 改 | `Kind` / `Copilot` / `Clone` |
| `RackAgent/Models/ModelConfig.cs` | 改 | 能力字段 |
| `RackAgent/Models/AppSettings.cs` | 改 | `Clone` 补字段 |
| `RackAgent/Services/IChatClientFactory.cs` | 新增 | 按 Kind 构造 `IChatClient` |
| `RackAgent/Services/OpenAICompatibleChatClientFactory.cs` | 新增 | 从 `AgentFactory` 抽出的原有逻辑 |
| `RackAgent/Services/Copilot/CopilotApiClient.cs` | 新增 | 兑换令牌、拉模型、探测账号 |
| `RackAgent/Services/Copilot/CopilotTokenCache.cs` | 新增 | 进程内令牌缓存 |
| `RackAgent/Services/Copilot/CopilotTokenProvider.cs` | 新增 | `AuthenticationTokenProvider` 实现 |
| `RackAgent/Services/Copilot/CopilotRequestHeaderPolicy.cs` | 新增 | 专有请求头 |
| `RackAgent/Services/Copilot/CopilotChatClientFactory.cs` | 新增 | Copilot 的 `IChatClientFactory` |
| `RackAgent/Services/Copilot/ICopilotAccountService.cs` / `CopilotAccountService.cs` | 新增 | 供设置界面「验证并获取模型」 |
| `RackAgent/Services/ModelCapabilities.cs` | 新增 | 能力兜底判定 + 有效 `ChatOptions` |
| `RackAgent/Services/AgentFactory.cs` | 改 | 改为按 Kind 分派，工具装配逻辑不动 |
| `RackAgent/Services/AgentService.cs` | 改 | 用 `ModelCapabilities` 计算有效参数 |
| `RackAgent/Services/SettingsStore.cs` | 改 | 归一化 `Kind`、补默认 `BaseUrl` |
| `RackAgent/ViewModels/ProviderItemViewModel.cs` | 改 | `Kind`、Token 语义、拉模型命令 |
| `RackAgent/ViewModels/SettingsViewModel.cs` | 改 | 分类型校验、切换类型清密钥、拉模型 |
| `RackAgent/Views/SettingsWindow.xaml` | 改 | 类型下拉、文案切换、按钮 |
| `RackAgent/App.xaml.cs` | 改 | DI 注册 |
| `RackAgent/RackAgent.csproj` | 改 | 显式引用 `System.ClientModel` 1.17.0 |

### 7.2 `IChatClientFactory`

```csharp
public interface IChatClientFactory
{
    ProviderKind Kind { get; }

    Task<IChatClient> CreateAsync(
        ModelProviderConfig provider,
        ModelConfig model,
        CancellationToken cancellationToken = default);
}
```

`AgentFactory` 注入 `IEnumerable<IChatClientFactory>`，按 `provider.KindValue` 选择；找不到则抛「不支持的提供商类型」。凭证缺失、Base URL 非法等校验从 `AgentFactory` **下沉**到各自工厂（Copilot 校验的是 GitHub Token，不是 API Key）。

### 7.3 `CopilotChatClientFactory` 关键代码

```csharp
public sealed class CopilotChatClientFactory : IChatClientFactory
{
    public ProviderKind Kind => ProviderKind.GitHubCopilot;

    public async Task<IChatClient> CreateAsync(
        ModelProviderConfig provider, ModelConfig model, CancellationToken ct)
    {
        var githubToken = _credentials.GetApiKey(provider.Id);
        if (string.IsNullOrWhiteSpace(githubToken))
            throw new InvalidOperationException(
                $"提供商「{provider.Name}」尚未配置 GitHub Token，请在设置中填写。");

        var endpoint = string.IsNullOrWhiteSpace(provider.BaseUrl)
            ? new Uri(CopilotDefaults.ApiBaseUrl)          // https://api.githubcopilot.com
            : new Uri(provider.BaseUrl.Trim());

        var options = new OpenAIClientOptions { Endpoint = endpoint };
        options.AddPolicy(
            new CopilotRequestHeaderPolicy(provider.Copilot ?? new CopilotProviderOptions()),
            PipelinePosition.BeforeTransport);

        var tokenProvider = new CopilotTokenProvider(
            githubToken, endpoint, provider.Copilot, _api, _cache);

        var client = new OpenAIClient(
            new BearerTokenPolicy(tokenProvider, scope: "copilot"),   // AuthenticationPolicy
            options);

        return client.GetChatClient(model.Id).AsIChatClient();
    }
}
```

### 7.4 `CopilotTokenProvider`

```csharp
internal sealed class CopilotTokenProvider : AuthenticationTokenProvider
{
    public override AuthenticationToken GetToken(GetTokenOptions options, CancellationToken ct)
        => GetTokenAsync(options, ct).GetAwaiter().GetResult();

    public override async Task<AuthenticationToken> GetTokenAsync(
        GetTokenOptions options, CancellationToken ct)
    {
        var token = await _cache.GetOrExchangeAsync(_githubToken, _endpoint, ct);
        return new AuthenticationToken(
            token.TokenValue, "Bearer",
            expiresOn: token.ExpiresAtUtc.AddSeconds(-60),
            refreshOn: token.RefreshAtUtc);
    }
}
```

### 7.5 请求头策略

```csharp
internal sealed class CopilotRequestHeaderPolicy : PipelinePolicy
{
    public override void Process(PipelineMessage message, IReadOnlyList<PipelinePolicy> pipeline, int i)
    {
        Apply(message.Request.Headers);
        ProcessNext(message, pipeline, i);
    }

    public override ValueTask ProcessAsync(PipelineMessage message, IReadOnlyList<PipelinePolicy> pipeline, int i)
    {
        Apply(message.Request.Headers);
        return ProcessNextAsync(message, pipeline, i);
    }

    private void Apply(PipelineRequestHeaders headers)
    {
        headers.Set("Copilot-Integration-Id", _o.IntegrationId);
        headers.Set("Editor-Version", _o.EditorVersion);
        headers.Set("Editor-Plugin-Version", _o.EditorPluginVersion);
        headers.Set("User-Agent", _o.UserAgent);
        headers.Set("X-GitHub-Api-Version", _o.GitHubApiVersion);
        headers.Set("OpenAI-Intent", "conversation-panel");
        headers.Set("X-Initiator", "user");
        headers.Set("X-Request-Id", Guid.NewGuid().ToString());
    }
}
```

> `PipelinePolicy` 是 `System.ClientModel.Primitives` 的抽象类，`ProcessAsync` 返回 `ValueTask`（已在 System.ClientModel 1.17.0 中确认）。

### 7.6 `CopilotApiClient`

纯 `HttpClient`，不依赖 OpenAI SDK，便于单独验证与将来复用：

| 方法 | 请求 | 用途 |
|---|---|---|
| `ExchangeTokenAsync` | `GET api.github.com/copilot_internal/v2/token` | 兑换短期令牌，返回 `token/expires_at/refresh_in/endpoints.api` |
| `ListModelsAsync` | `GET {base}/models` | 拉模型清单与 `capabilities` |
| `GetUserAsync` | `GET api.github.com/copilot_internal/user` | 探测订阅/席位（可选，用于"验证"按钮的友好提示） |

超时 20s；错误统一转换为携带 `StatusCode` 与用户可读消息的 `CopilotException`。

### 7.7 `ModelCapabilities`

```csharp
public static class ModelCapabilities
{
    public static bool SupportsTemperature(ModelConfig model) =>
        model.SupportsTemperature ?? !IsReasoningModel(model.Id);

    public static ChatOptions Build(ChatOptions source, ModelConfig? model)
    {
        var options = source.Clone();
        if (model is not null)
        {
            if (!SupportsTemperature(model)) options.Temperature = null;
            if (model.MaxOutputTokens is > 0 and var max) options.MaxOutputTokens = max;
        }
        return options;
    }
}
```

`IsReasoningModel` 用前缀启发式（`o1`/`o3`/`o4`/`gpt-5` 等），**仅作为兜底**；`/models` 返回的能力或用户显式设置优先。

---

## 8. 界面设计

### 8.1 提供商卡片（Copilot 类型）

```
┌──────────────────────────────────────────────────────────┐
│ [GitHub Copilot          ] 类型[GitHub Copilot ▾] [删除] │
│ 接口地址（留空使用官方入口）                              │
│ [https://api.githubcopilot.com                        ]  │
│ GitHub Token                              [验证并获取模型]│
│ [••••••••••••••••••••••  ]            [清除]            │
│ ✓ 已保存令牌   留空表示不修改。                           │
│ 模型                                                      │
│ [gpt-4.1              ] [删除]                           │
│ [claude-sonnet-4      ] [删除]                           │
│ [添加模型]                                                │
└──────────────────────────────────────────────────────────┘
```

- 「类型」放在卡片右上，`ComboBox`：`OpenAI 兼容` / `GitHub Copilot`。
- 切换类型时的行为：`BaseUrl` 若为另一类型的默认值则替换；**清空该提供商已保存的密钥**并提示（避免 API Key 与 GitHub Token 语义错配）。
- Copilot 类型下隐藏「温度」相关无关项（温度仍走「通用」页全局设置）。
- 「验证并获取模型」：`CanExecute` = 有可用 Token 且未在忙碌中。

### 8.2 「验证并获取模型」流程

```
点击 ──▶ 取值（输入框优先，其次已存密钥）
     ──▶ ExchangeTokenAsync        失败 → 状态栏红字（见 §10 映射）
     ──▶ 用 endpoints.api 回填 BaseUrl（仅当用户留空或仍是默认值）
     ──▶ ListModelsAsync
     ──▶ 过滤：model_picker_enabled != false 且 capabilities.type == "chat"
     ──▶ 重建 Models 集合（保留用户手工加且不在返回列表中的项）
     ──▶ 「已获取 N 个模型」；同步填充能力字段
```

### 8.3 界面外的状态显示

`AgentService.CurrentModel` 已是 `"{提供商名} · {模型}"`，无需改动；提供商名默认填「GitHub Copilot」即可。

---

## 9. 配置示例

### 9.1 `appsettings.json`（可选，作为开箱示例）

```json
{
  "RackAgent": {
    "DefaultModel": { "ProviderId": "openai", "ModelId": "gpt-4o-mini" },
    "Providers": [
      {
        "Id": "openai",
        "Name": "OpenAI",
        "Kind": "openai-compatible",
        "BaseUrl": "https://api.openai.com/v1",
        "Models": [ { "Id": "gpt-4o-mini" }, { "Id": "gpt-4o" } ]
      },
      {
        "Id": "copilot",
        "Name": "GitHub Copilot",
        "Kind": "github-copilot",
        "BaseUrl": "https://api.githubcopilot.com",
        "Models": [
          { "Id": "gpt-4.1", "DisplayName": "GPT-4.1" },
          { "Id": "claude-sonnet-4", "SupportsTemperature": false }
        ]
      }
    ]
  }
}
```

> 示例里不写 `Copilot` 节点即用默认请求头；需要覆盖时再加：
> `"Copilot": { "EditorVersion": "vscode/1.110.0", "EditorPluginVersion": "copilot-chat/0.40.0" }`。
> 上述 `copilot` 提供商条目**是否放入默认 `appsettings.json`，取决于 §11 的路线选择**：选 B 则默认给 `github-models` 一条，选 C 则只给示例、不打进默认配置。

### 9.2 用户 `settings.json`

只写 `Id + Enabled` 的老规则不变；提供商条目会随 `_settingsStore.Save` 写出 `Kind` 与 `Copilot`。

### 9.3 凭证

`%AppData%\RackAgent\credentials.json`：`{ "copilot": "<DPAPI 加密的 GitHub Token>" }`。
也可用环境变量 `RACKAGENT_API_KEY_COPILOT` 覆盖（现有机制天然支持）。

---

## 10. 错误处理与用户提示

| 触发点 | HTTP / 异常 | 用户可见文案 |
|---|---|---|
| 兑换令牌 | 401 `Bad credentials` | GitHub Token 无效或已过期，请重新生成。 |
| 兑换令牌 | 403 / `Copilot is not available` | 该账号没有 GitHub Copilot 订阅或未开通 Chat。 |
| 兑换令牌 | 404 | GitHub 接口已变更，请检查网络或稍后重试。 |
| 兑换令牌 | 网络异常 / 超时 | 无法连接 GitHub，请检查网络与代理。 |
| 聊天请求 | 401 | Copilot 令牌失效，请重试（策略内已自动刷新一次）。 |
| 聊天请求 | 400 `model not supported` | 模型「X」当前不可用或该账号无权使用，请在设置中更换。 |
| 聊天请求 | 400 `temperature` is not supported | 模型「X」不支持温度参数。已由 `ModelCapabilities` 按模型名自动抑制；若仍出现，点「获取模型」重拉能力，或手动在 `settings.json` 把该模型 `SupportsTemperature` 设为 `false`。 |
| 聊天请求 | 429 | Copilot 请求频率超限，请稍后重试。 |
| 聊天请求 | 5xx | Copilot 服务暂时不可用，请稍后重试。 |
| 保存设置 | 未填 Token | 保存不阻断，但状态提示「尚未配置 GitHub Token」；发送时由 `AgentFactory` 抛出明确消息。 |

`AgentService.SendAsync` 现有逻辑已把异常文本作为 `Error` 事件渲染，改装只需在 `CopilotException` 里产出中文消息，无需改 UI。

---

## 11. 安全与合规

### 11.1 风险是什么

1. **这不是官方公开 API。** `copilot_internal/v2/token` 与 `api.githubcopilot.com` 是 Copilot 客户端内部使用的接口，无稳定性承诺，GitHub 可随时改协议、换入口、收紧白名单，甚至按调用方封禁。
2. **许可风险。** GitHub 把 Copilot 订阅限定在受支持的编辑器/客户端内使用；把订阅用于自建客户端可能违反 Copilot 服务条款。GitHub 官方也明确表示 Copilot **不提供**可直接使用的独立 API Key（见 [community discussion #156263](https://github.com/orgs/community/discussions/156263)）。
3. **凭证安全**（与是否接受风险无关，必须做）：GitHub Token 等同于账号权限——只申请最小权限、只存 DPAPI、不写日志、不落明文；短期 Copilot Token 只存内存。
4. **外部工具风险不变**：工具调用仍走原有确认机制。

### 11.2 如果不接受风险：三条可选路线

| | 路线 | 合规性 | 是否消耗 Copilot 订阅额度 | 代码改动 | 稳定性 |
|---|---|---|---|---|---|
| **A** | 用户自建网关（LiteLLM / one-api 等），RackAgent 只连本地 OpenAI 兼容端点 | 风险移出 RackAgent，由用户自担 | 是（看网关后端） | **0** | 取决于网关 |
| **B** | 内置 **GitHub Models**（官方公开推理 API） | ~~官方文档化、条款允许~~ **已于 2026-07-30 下线** | **否**（走 Models 自有额度/账单） | ~~+0.5d~~ | ~~官方维护~~ |
| **C** | 本设计：Copilot 内部接口 | 存在条款争议 | 是 | +4d | 无承诺 |

**路线 A（零改动，今天就能用）**
RackAgent 已经支持任意 OpenAI 兼容 Base URL。用户自己跑一个网关（如 LiteLLM 的 `github-copilot` 提供方），在设置里加一个普通提供商指向 `http://localhost:4000/v1` 即可。优点是我们二进制里没有任何争议代码；缺点是网关侧做的是同一件事，**只是把责任从应用移到了用户自管的进程**，并没有消解条款问题。

**路线 B（推荐作为"合规基线"）**
GitHub Models 是 GitHub 官方公开、文档化的推理服务，OpenAI 兼容：

```
POST https://models.github.ai/inference/chat/completions
Authorization: Bearer <GitHub PAT>
```

- 认证：GitHub PAT；细粒度 PAT 需勾选 `Models: read`，classic PAT 无需额外配置（见 [2025-05-15 changelog](https://github.blog/changelog/2025-05-15-modelsread-now-required-for-github-models-access/)）。
- 同时提供 `/models`、`/embeddings`，与 Copilot 一样是标准 OpenAI 协议。
- 额度：免费层按账号层级限速（量级为每分钟十余次、每天百余次请求），**有 Copilot 许可的账号限额更高**；2025-06 起支持按量付费与 BYOK（见 [changelog](https://github.blog/changelog/2025-06-24-github-models-now-supports-moving-beyond-free-limits/)）。
- 定位是开发/试验，官方不建议直接当生产后端（见 [GitHub 博客](https://github.blog/ai-and-ml/llms/solving-the-inference-problem-for-open-source-ai-projects-with-github-models/)）。

**路线 C（本设计）**
仅当诉求是「**消耗我已有的 Copilot 订阅 premium request 额度**」时才有意义——因为上面两种方式都不走 Copilot 订阅。若接受风险，建议按 §11.4 收敛。

### 11.3 关键区分：Copilot 订阅 ≠ GitHub Models

这是选型时最容易搞混的一点：

- **GitHub Models**：按 GitHub 账号计费/限速，与是否订阅 Copilot 无关（订阅只影响限额档位）。想"用 GitHub 账号调模型"→ 选它，合规。
- **Copilot 订阅**：额度属于 Copilot 产品，官方只允许在受支持客户端内消费。想"用我的 Copilot 订阅额度"→ 只有路线 C（或 A 让网关去做）。

### 11.4 若选 C：收敛措施

1. 类型下拉里标为「GitHub Copilot（实验性）」，**默认不出现在新配置里**，需用户手动添加并勾选一行声明后才可用。
2. 声明文案（灰字，勾选后保存）：使用个人 Copilot 订阅可能受 GitHub 服务条款限制；接口非公开、无稳定性保证；由使用者自行承担后果。
3. README 与 DESIGN.md 同步加免责说明；不做任何"绕过订阅校验"的行为（例如不伪造设备指纹、不做多账号轮换）。
4. 请求头可配置（§6.3），GitHub 改白名单时用户可自救。

### 11.5 若选 B：增量设计（+0.5 人日）

与路线 C **共用** `IChatClientFactory`、`ModelCapabilities`、宽松 `/models` 解析和「验证并获取模型」UI，只多一个工厂：

```csharp
public sealed class GitHubModelsChatClientFactory : IChatClientFactory
{
    public ProviderKind Kind => ProviderKind.GitHubModels;

    public Task<IChatClient> CreateAsync(ModelProviderConfig provider, ModelConfig model, CancellationToken ct)
    {
        var pat = _credentials.GetApiKey(provider.Id)
            ?? throw new InvalidOperationException($"提供商「{provider.Name}」尚未配置 GitHub Token。");

        var endpoint = string.IsNullOrWhiteSpace(provider.BaseUrl)
            ? new Uri("https://models.github.ai/inference")
            : new Uri(provider.BaseUrl.Trim());

        // 不需要兑换、不需要专有请求头：PAT 直接作 Bearer
        IChatClient chatClient = new OpenAIClient(
                new ApiKeyCredential(pat),
                new OpenAIClientOptions { Endpoint = endpoint })
            .GetChatClient(model.Id)
            .AsIChatClient();

        return Task.FromResult(chatClient);
    }
}
```

配置面变化：`ProviderKinds` 增加 `"github-models"`，`Kind` 仍是字符串，UI 类型下拉多一项。其余（数据模型、凭证存储、校验、模型拉取）与路线 C 完全一致。

### 11.6 决策结果

> ⚠️ 本节结论已被 §16 取代：路线 B（GitHub Models）已于 2026-07-30 下线，最终落地方式为「CC Switch 本地路由 + OpenAI Responses 通道」，见 §16。

**当时的决定：只实现 GitHub Models，不做 Copilot 内部接口。** 保留此记录以便追溯。

- 合规成本、稳定性和工作量三者都最优；且与路线 C 共享的抽象（`IChatClientFactory`、`ModelCapabilities`、`/models` 解析、界面）已经全部落地。
- 路线 C 的完整设计（令牌兑换、`BearerTokenPolicy`、请求头策略、错误映射）保留在本文第 4~7 章，作为将来若改变决策时的备档。
- 若用户仍需要 Copilot 订阅额度，走路线 A：把外部网关作为普通 OpenAI 兼容提供商接入，RackAgent 侧零改动。


---

## 12. 验证方案

仓库当前没有测试工程，沿用 DESIGN.md §13 的「隔离冒烟」做法，分三层：

### L1 单元级（建议新增 `RackAgent.Tests`，可选）

- `ProviderKinds.Parse`：未知值、大小写、空值 → `OpenAICompatible`。
- 旧 `settings.json`（无 `Kind`）反序列化 → `KindValue == OpenAICompatible`。
- `CopilotTokenCache`：同一 Token 两次取只兑换一次；过期后重新兑换（用假 `HttpMessageHandler` + 可注入时钟）。
- `CopilotRequestHeaderPolicy`：构造 `PipelineMessage`，验证 8 个头部齐全、`X-Request-Id` 每次不同。
- `ModelCapabilities.Build`：`SupportsTemperature=false` 时 `ChatOptions.Temperature == null`。

### L2 隔离冒烟（`RACKAGENT_DATA_DIR` 指向临时目录）

- 启动后 `Providers` 同时含两类提供商，默认模型解析正确。
- 关闭/开启 Copilot 提供商不影响 OpenAI 提供商。
- 构造 `AgentFactory.CreateAsync` 时：无 Token → 明确异常；有假 Token → 兑换失败错误可读。

### L3 真实联调（人工）

1. 粘贴真实 PAT → 点「验证并获取模型」→ 模型列表非空、BaseUrl 已回填。
2. 选 `gpt-4.1` 设为默认 → 发送「你好」→ 流式回复正常。
3. 触发工具调用（问「现在几点」）→ 确认弹窗 → 结果回填 → 二次回复正常。
4. 选一个推理模型（如 `o4-mini`）→ 验证不因 `temperature` 报 400。
5. 连续对话 > 25 分钟（跨令牌过期点）→ 自动刷新成功，无需重启。
6. 错误路径：错误 Token、断网、无订阅账号。
7. （若实现路线 B）类型选「GitHub Models」→ 拉模型 → 选模型对话成功；验证不需要兑换令牌、无专有请求头。

### 验收标准

- `dotnet build -c Release` 0 错误 0 警告。
- 上述 L2 全通过、L3 的 1/2/3/5 通过。
- 旧用户的 `settings.json` 不做任何修改也能正常启动并对话（回归）。

---

## 13. 任务拆解

| # | 任务 | 产出 | 预估 | 状态 |
|---|---|---|---|---|
| T1 | 模型层：`ProviderKind`、`CopilotProviderOptions`、`ModelConfig` 能力字段、`Clone` 补全 | 编译通过 | 0.5d | ✅ 已交付（不含 `CopilotProviderOptions`，属路线 C） |
| T2 | `IChatClientFactory` 抽象 + 抽出 `OpenAICompatibleChatClientFactory` + `AgentFactory` 改造 | 现有功能不回归 | 0.5d | ✅ 已交付 |
| T3 | `CopilotApiClient` / `CopilotTokenCache` / `CopilotTokenProvider` / `CopilotRequestHeaderPolicy` / `CopilotChatClientFactory` | 可发一次真实对话 | 1.0d | ⛔ 未纳入（路线 C） |
| T4 | `ModelCapabilities` + `AgentService` 有效参数 + `SettingsStore` 归一化 | 推理模型可用 | 0.5d | ✅ 已交付 |
| T5 | 设置界面（类型下拉、文案、获取模型、切换类型清密钥） | UI 可用 | 1.0d | ✅ 已交付 |
| T6 | 错误映射、合规提示、DESIGN.md 更新、验证 | 冒烟记录 | 0.5d | ✅ 已交付 |
| T7 | `ProviderKinds.GitHubModels` + `GitHubModelsChatClientFactory` + UI 类型项 + 模型拉取 | GitHub Models 可对话 | 0.5d | ✅ 已交付 |
| | **合计（路线 B 范围）** | | **~1.5 人日** | |

依赖顺序：T1 → T2 → T3 → T4/T5 可并行 → T6。

---

## 14. 风险与开放问题

| 风险 | 影响 | 缓解 |
|---|---|---|
| GitHub 改接口/白名单 | 功能整体失效 | 请求头做成配置项；错误提示指向「检查更新」 |
| 账号为 Business/Enterprise | 入口域名不同 | 兑换响应的 `endpoints.api` 优先；BaseUrl 可手改 |
| 推理模型拒绝 `temperature` | 400 | `ModelCapabilities` + 按模型开关 |
| `/models` 返回未知字段结构 | 拉取失败 | 解析用 `JsonDocument` 宽松读取，字段缺失走默认值 |
| 打开设置即兑换令牌 | 无谓网络与失败噪音 | 只在「验证/保存/实际发送」时兑换 |

**已确认的决策：**

1. ✅ 只做 PAT 粘贴登录，不接 Device Flow。
2. ✅ 温度保持「通用」页全局生效，仅在模型不支持时抑制。
3. ✅ **合规路线选 B：只实现 GitHub Models。**

若将来改选 B+C，任务表追加：

| # | 任务 | 产出 | 预估 |
|---|---|---|---|
| T8 | `CopilotApiClient` / `CopilotTokenProvider` / `CopilotRequestHeaderPolicy` / `CopilotChatClientFactory` + 类型项 + 声明勾选 | Copilot 订阅可用 | 3.0d |

---

## 16. 已落地路径：CC Switch 本地路由 + OpenAI Responses（2026-12 实测）

路线 B 下线后，实际可用的方案是**用户自建网关（路线 A）+ Responses 通道**。以下为在真实环境（CC Switch 4.0.52 + Copilot Business）验证通过的配置。

### 16.1 拓扑

```
RackAgent ── OpenAI Responses ──▶ http://127.0.0.1:15721/v1
                                        │  CC Switch 本地路由（进程内）
                                        ▼
                              https://api.business.githubcopilot.com
                                        │  GitHub 账号 OAuth（Copilot 订阅）
                                        ▼
                                   Copilot Business
```

RackAgent 侧不含任何 Copilot 专有逻辑：它只认「一个 Base URL + 一个 Bearer + `/responses` 端点」。

### 16.2 配置

| 字段 | 值 |
|---|---|
| 类型 | `OpenAI 兼容（Responses）` |
| Base URL | `http://127.0.0.1:15721/v1` |
| API Key | 任意非空（CC Switch 不校验；填 `~/.claude/settings.json` 里的 `ANTHROPIC_AUTH_TOKEN` 亦可） |
| 模型 | 点「获取模型」自动拉取 21 个，或手填 `gpt-6.1-sol` |

### 16.3 实测结论

| 探测 | 结果 |
|---|---|
| `POST /v1/chat/completions` | ❌ 所有模型 `400 unsupported_api_for_model`（「model X is not accessible via the /chat/completions endpoint」） |
| `POST /v1/responses` | ✅ 200 |
| `POST /v1/responses` + `temperature` | ❌ `400 Unsupported parameter: 'temperature'` |
| `GET /v1/models` | ✅ 200，21 个模型，字段为 Codex 形状（`slug` / `display_name`） |
| RackAgent 全链路（`openai-responses` 工厂） | ✅ 流式对话返回正常文本 |

### 16.4 由此确定的代码约定

1. **必须支持 Responses 端点**：Copilot 的 GPT-6 / MAI 系列只走 `/responses`，Chat Completions 全系列被拒。故 `ProviderKind` 同时保留 `openai-compatible` 与 `openai-responses` 两种。
2. **temperature 必须按模型抑制**：`gpt-<major>≥5` 与 `o1/o3/o4` 系一律不发 `temperature`，否则 400；`gpt-4.1` 及更早仍然发送。
3. **模型清单要兼容 `slug`**：Codex 形状（CC Switch）用 `slug` / `display_name`，OpenAI 用 `id` / `name`，解析器两者都认。
4. **「获取模型」对 `/v1/chat/completions` 与 `/responses` 都适用**：清单端点与推理端点相互独立。

### 16.5 使用约束

- **CC Switch 必须运行且路由开启**。未启动时 RackAgent 会报「无法连接 127.0.0.1，请检查 Base URL、网络与代理设置」。
- **版本要求 ≥ 4.0.52**。3.14.1 的 Copilot 代理把 warmup 兜底写死 `gpt-5-mini`（已被 GitHub 下线），所有请求必然失败；4.0.52 起废弃该行为并支持按模型选择 Responses / Chat Completions。
- **Codex 路由需要配供应商**：`/v1/models`、`/v1/responses`、`/v1/chat/completions` 都归 Codex 路由管；只开 Claude 路由时它们返回 `503 未配置供应商`。
- **条款风险仍在网关侧**：CC Switch 自己也在 README 声明「在官方客户端外使用订阅可能违反服务条款，请自行评估」。
