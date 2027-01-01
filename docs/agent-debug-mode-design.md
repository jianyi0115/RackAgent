# RackAgent 全局调试模式设计稿（简化版）

> **状态：设计稿，尚未实现。** 本文描述应用级全局调试模式的简化方案，覆盖普通模式与知识库问答模式。首期不做知识库内部检索决策的细粒度埋点。

目标：用一个**很薄的包装层**让开发人员看到每一轮 Agent 运行的完整输入输出与提示词过程：

- 普通模式与知识库问答模式都适用；
- 用户输入、模型实际收到的 messages/ChatOptions、模型流式/非流式输出；
- 模型返回的工具调用（`FunctionCallContent` / `FunctionResultContent`）及后续带工具结果的模型调用；
- 知识库模式下的树导航 prompt/响应与最终注入证据后的生成请求（通过同一个 `IChatClient` 包装自动捕获）；
- 错误、取消、零命中分支；
- 内存保存、手动导出，不写知识库、不写会话。

---

## 1. 范围与关键取舍

### 1.1 首期采集内容

**所有模式通用：**

1. 本轮输入、最终输出、状态（completed / zero_hit / error / cancelled）、总耗时。
2. 运行配置快照：
   - 当前模式（普通 / 知识库问答）；
   - 模型显示名（如 `默认 · deepseek-flash`，不含密钥）；
   - `SystemPrompt`（普通模式生效值）；
   - 请求与生效的 `Temperature` / `MaxOutputTokens`（`ModelCapabilities.Build` 收敛后的实际值）；
   - 已配置工具集/工具名称、是否启用、是否需要确认（只记配置，不包装工具）。
3. 模型调用列表（每次调用一条记录）：
   - 调用序号、流式/非流式、开始时间、耗时、首字耗时（流式）、错误/取消；
   - 调用实际收到的 `messages` 快照：role、AuthorName、Text、各 contents；可取得时标注消息来源（ChatHistory / AIContextProvider / External）；
   - 实际收到的 `ChatOptions` 白名单字段：Instructions、Temperature、MaxOutputTokens、Tools 名称/描述、ResponseFormat；
   - 原始响应：文本、reasoning（可开关）、`FunctionCallContent`（工具名、CallId、参数）、`FunctionResultContent`（CallId、结果）、usage（如提供）。
4. Agent 事件记录：按顺序记录本轮 `AssistantText` 增量（或合并后的输出）、`ToolCall`、`ToolResult`、`Status`、`Error`、`QaSources` 事件（首期只记录事件类型/文本/工具名/来源数量或摘要），用于还原 UI 实际看到的过程。最终输出仍由 `AssistantText` 汇总。
5. 知识库问答模式：
   - 因为 `AgentFactory` 包装后的 `IChatClient` 同时交给 `Agent` 和 `KnowledgeQaEngine.ChatClient`，`TreeNavigator` 的 `GetResponseAsync` 导航调用会作为**非流式模型调用**被自动捕获（包含 system/user prompt 与原始 JSON 回复）；
   - `AgentService` 在 `RunStreamingAsync` 前完成证据注入，`RecordingChatClient` 捕获的流式生成请求中自然包含 `TextSearchProvider` 注入后的 `[资料 n]` 证据消息、图片 ID/描述、会话历史与本轮问题；
   - 零命中固定拒答：不产生模型调用，trace 记录 `Status=ZeroHit`、输入与固定拒答输出。

**明确不做（首期）：**

- 不记录 BM25 tokens / `MATCH` 表达式 / 候选排序；
- 不记录候选文档排除原因；
- 不记录树导航解析后的 `drillDown/answerNodes`、非法 ID、词面回退/降级判定；
- 不记录证据装配的 TopK/字符预算跳过原因；
- 不记录深层图片元数据单独视图（最终生成请求里的资料文本已包含图片 ID/描述）；
- 不单独记录“确认弹窗允许/拒绝”的结构化结果：工具参数、工具结果/拒绝文案已经能从模型响应的 `FunctionCallContent/FunctionResultContent`、Agent 事件以及后续模型请求的 tool result 消息中看到。若后续确需精确结构化确认记录，再增加 `IToolConfirmationService` 装饰器即可，不改工具调用链。

### 1.2 明确不做的事情

- 不做断点/重放、远程上报、云端日志。
- 不把调试数据发给任何模型。
- 不默认写盘；不写入 `knowledge/`、`conversations/`、`settings.json`、`AgentSession`。
- 不记录 API Key、Authorization、Provider 凭证、图片二进制。
- 不修改 `ConfirmingAIFunction`、不新增 `DebuggingAIFunction`、不改 `RackAgent.KnowledgeQa` 检索实现。
- 入库调试（解析/树生成/caption 的独立 trace）留到二期；首期仅依赖通用 `IChatClient` 包装，若导入时开启调试且存在活动 trace 之外无自动入库 trace。

---

## 2. 方案：包装 `IChatClient` + AgentService 回合记录

### 2.1 为什么是包装 `IChatClient` 而不是只包装 `AIAgent`

- 只包装 `AIAgent.RunStreamingAsync` 能看到输入字符串和输出更新（文本/工具调用/工具结果事件），但看不到 `ChatClientAgent` 内部组装后的最终 messages 与 ChatOptions（系统指令、历史、TextSearchProvider 注入证据、工具 schema）。
- 在 `AgentFactory` 中把 `IChatClient` 包装一层 `RecordingChatClient` 后，再交给 `AsAIAgent`/`runtimeFactory`：
  - 能看到真正发给模型的所有内容；
  - 同一个实例同时被 `KnowledgeQaEngine.ChatClient` 使用，所以 QA 导航调用（非流式 `GetResponseAsync`）和生成调用（流式）都会自动进入调用列表；
  - 不需要在 `TreeNavigator`、`KnowledgeQaRetriever`、`KnowledgeQaRuntime` 中埋任何点；
  - `AgentService` 仍在现有 `StreamAgentUpdatesAsync` 处旁路记录本轮的输入/事件/最终输出。

### 2.2 总体流程

```text
AgentService.SendAsync(input, progress, ct)
  │
  ├─ 调试开启（settings.Debug.Enabled 或 RACKAGENT_DEBUG=1）:
  │    trace = DebugStore.BeginTrace(input, mode, configSnapshot)
  │    AgentDebugContext.Current = new AgentDebugRecorder(trace)   // AsyncLocal
  │
  ├─ 普通模式：
  │    RunStreamingAsync -> RecordingChatClient（AgentFactory 中包装）
  │       ├─ 记录每次 ModelCallTrace: 实际 messages/ChatOptions
  │       ├─ 记录模型响应文本/reasoning/FunctionCall/FunctionResult/usage
  │       └─ 工具执行由 MAF 内部完成；后续模型调用携带 tool result 消息也被捕获
  │    AgentService 记录 AgentEventTrace + FinalOutput
  │
  ├─ 知识库问答模式：
  │    ├─ 导航 GetResponseAsync -> 同一个 RecordingChatClient -> 非流式 ModelCallTrace（prompt + 原始 JSON）
  │    ├─ 零命中：不调用生成；记录 Status=ZeroHit 与固定拒答
  │    └─ 有命中：RunStreamingAsync -> 流式 ModelCallTrace（含注入后的资料消息）
  │         AgentService 记录 AgentEventTrace（含 QaSources）与 FinalOutput
  │
  └─ finally:
       写入 FinishedAt/DurationMs/Status/Error/FinalOutput
       DebugStore.Complete(trace)
       AgentDebugContext.Current = null
```

### 2.3 调试开关生效时机

- 调试开关在 `ApplySettingsAsync` 重建 Agent 时生效：`AgentFactory` 根据 `settings.Debug.Enabled`（或环境变量覆盖 `RACKAGENT_DEBUG=1`）决定是否包装 `IChatClient`。
- 设置页保存后现有流程本来就会调用 `ApplySettingsAsync` 重建 Agent，所以切换调试开关后下一轮即生效。
- 环境变量覆盖在构建 Agent 时读取一次（进程内生效；不写回设置）。
- 若 Agent 构建/发送时开关关闭：不创建 `RecordingChatClient`、不创建 trace、不分配 recorder。

---

## 3. 配置设计

### 3.1 `AgentDebugOptions`（新增，`RackAgent/Models/AgentDebugOptions.cs`）

```csharp
public sealed class AgentDebugOptions
{
    public bool Enabled { get; set; } = false;              // 默认关闭
    public int MaxTracesInMemory { get; set; } = 20;        // 1..100，环形缓冲保留最近 N 轮
    public int MaxCapturedTextChars { get; set; } = 200000; // 单字段文本上限，超出截断并标记 truncated
    public bool CaptureReasoning { get; set; } = true;       // 是否记录模型 reasoning 内容
}
```

`AppSettings` 增加顶层属性：

```csharp
public AgentDebugOptions Debug { get; set; } = new();
```

同步修改点：

- `AppSettings.Clone()` 复制 `Debug = Debug.Clone()`。
- `AgentDebugOptions.Clone()` 与校验（`MaxTracesInMemory ∈ [1,100]`、`MaxCapturedTextChars >= 1000`）。
- `RackAgent/appsettings.json` 的 `RackAgent` 节增加 `Debug` 默认对象。
- `SettingsStore.Load()`：用户 settings.json 没有 `Debug` 节时继承 appsettings 默认（沿用现有 `EnsureKnowledgeQa` 显式检测思路，不能只依赖属性初始化器）。
- `SettingsViewModel.Load()/SaveAsync()`：保留并带回 `Debug` 对象；保存前校验；失败不写盘、不关窗。
- 环境变量 `RACKAGENT_DEBUG=1` 临时强制开启，仅进程内生效。

### 3.2 设置页

`SettingsWindow` 新增独立「调试」Tab（全局）：

- 开关 `开启开发者调试模式`；
- 敏感数据提示：  
  “调试模式会把用户输入、模型请求/回复、系统提示词、知识库证据文本与工具调用结果保存在本进程内存中；仅用于本地开发排查，请勿在涉密环境开启，导出前请确认内容。”
- 数值：`MaxTracesInMemory`、`MaxCapturedTextChars`（可编辑或高级参数在 settings.json）；
- 按钮：`打开调试窗口…`。

---

## 4. 数据模型（精简）

放在 `RackAgent/Diagnostics/AgentDebugModels.cs`，全部可 JSON 序列化（camelCase）。

```csharp
public enum AgentDebugMode { Normal, KnowledgeQa }

public enum AgentDebugTraceStatus
{
    Running,
    Completed,
    ZeroHit,
    Error,
    Cancelled,
}

public sealed class AgentDebugTrace
{
    public string TraceId { get; set; } = Guid.NewGuid().ToString("N");
    public AgentDebugMode Mode { get; set; } = AgentDebugMode.Normal;
    public AgentDebugTraceStatus Status { get; set; } = AgentDebugTraceStatus.Running;
    public string Input { get; set; } = string.Empty;
    public string? FinalOutput { get; set; }
    public string? Error { get; set; }
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset FinishedAt { get; set; }
    public long DurationMs { get; set; }
    public bool Truncated { get; set; }

    public AgentConfigSnapshot Config { get; set; } = new();
    public List<ModelCallTrace> ModelCalls { get; set; } = new();
    public List<AgentEventTrace> Events { get; set; } = new();
}

public sealed class AgentConfigSnapshot
{
    public AgentDebugMode Mode { get; set; }
    public bool KnowledgeQaEnabled { get; set; }
    public string? ModelDisplay { get; set; }
    public string? SystemPrompt { get; set; }
    public float RequestedTemperature { get; set; }
    public float? EffectiveTemperature { get; set; }
    public int RequestedMaxOutputTokens { get; set; }
    public int? EffectiveMaxOutputTokens { get; set; }
    public List<ConfiguredToolSetTrace> ConfiguredToolSets { get; set; } = new();
}

public sealed class ConfiguredToolSetTrace
{
    public string Id { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public bool Enabled { get; set; }
    public bool RequireConfirmation { get; set; }
    public string Status { get; set; } = string.Empty; // Loaded / Failed / Empty
    public List<string> ToolNames { get; set; } = new();
}
```

### 4.1 模型调用记录

```csharp
public sealed class ModelCallTrace
{
    public int Index { get; set; }                // 从 1 开始，包含导航/工具循环/生成所有调用
    public bool Streaming { get; set; }           // false=GetResponseAsync（如 QA 导航），true=流式生成
    public DateTimeOffset StartedAt { get; set; }
    public long DurationMs { get; set; }
    public long? FirstTokenMs { get; set; }

    public List<DebugMessageTrace> Messages { get; set; } = new();
    public DebugChatOptionsTrace Options { get; set; } = new();

    public string ResponseText { get; set; } = string.Empty;
    public string? ReasoningText { get; set; }
    public List<DebugContentTrace> ResponseContents { get; set; } = new();

    public DebugUsageTrace? Usage { get; set; }
    public string? Error { get; set; }
    public bool Cancelled { get; set; }
}

public sealed class DebugMessageTrace
{
    public string Role { get; set; } = string.Empty;
    public string? AuthorName { get; set; }
    public string? MessageSource { get; set; }     // AIContextProvider / ChatHistory / External（可取得时）
    public string? MessageSourceId { get; set; }
    public string? Text { get; set; }
    public List<DebugContentTrace> Contents { get; set; } = new();
}

public sealed class DebugContentTrace
{
    public string Type { get; set; } = "text"; // text | reasoning | functionCall | functionResult | data | ...
    public string? Text { get; set; }
    public string? Name { get; set; }
    public string? CallId { get; set; }
    public string? ArgumentsJson { get; set; }
    public string? ResultText { get; set; }
    public string? MediaType { get; set; }
    public int? DataLength { get; set; }
}

public sealed class DebugChatOptionsTrace
{
    public string? Instructions { get; set; }
    public float? Temperature { get; set; }
    public int? MaxOutputTokens { get; set; }
    public string? ResponseFormatType { get; set; }
    public List<DebugToolDescriptorTrace> Tools { get; set; } = new();
}

public sealed class DebugToolDescriptorTrace
{
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
}

public sealed class DebugUsageTrace
{
    public long? InputTokenCount { get; set; }
    public long? OutputTokenCount { get; set; }
    public long? TotalTokenCount { get; set; }
}
```

### 4.2 Agent 事件记录

```csharp
public sealed class AgentEventTrace
{
    public DateTimeOffset Timestamp { get; set; }
    public string Kind { get; set; } = string.Empty; // AssistantText | ToolCall | ToolResult | Status | Error | QaSources
    public string Text { get; set; } = string.Empty;
    public string? ToolName { get; set; }
    public List<string>? SourceSummaries { get; set; } // QaSources 时记录 "[n] 文档标题 · 章节路径"
}
```

> 说明：`DataContent` 不记录字节，只记 `MediaType/DataLength`。`ChatOptions` 只记录白名单字段，不整体序列化 `AdditionalProperties`。reasoning 内容受 `CaptureReasoning` 控制。

---

## 5. 实现设计

### 5.1 `RecordingChatClient`（新，`RackAgent/Services/RecordingChatClient.cs`）

实现 `IChatClient` 的透明装饰器：

```csharp
public sealed class RecordingChatClient(IChatClient inner) : IChatClient
{
    // GetResponseAsync / GetStreamingResponseAsync:
    // 1. 读取 AgentDebugContext.Current；为空直接调用 inner 透传
    // 2. 调用前记录 ModelCallTrace（Index/Streaming/Messages/ChatOptions 快照）
    // 3. 原样转发/返回 inner 结果，旁路累积文本、reasoning、FunctionCall/FunctionResult、Usage
    // 4. 记录耗时、首字耗时、异常、取消；异常与取消原样抛出
}
```

要点：

- **不能缓冲流式输出**：必须逐条 `yield return`；只旁路累积。
- 调用序号由当前 `AgentDebugRecorder` 分配；同一次 SendAsync 中多次模型调用按 Index 递增。
- 非流式 `GetResponseAsync`（QA 树导航）记录完整 `ChatResponse` 的 `Messages` 内容（文本/function call/result 等）。
- 流式 `GetStreamingResponseAsync` 逐条记录 `ChatResponseUpdate`：文本增量合并到 `ResponseText`，`ReasoningContent`（若存在）合并到 `ReasoningText`，`FunctionCallContent/FunctionResultContent` 追加到 `ResponseContents`，usage 记录到 `Usage`。
- 消息来源标注：使用 `GetAgentRequestMessageSourceType()/GetAgentRequestMessageSourceId()`（MAF 1.29.0）或空；只作展示辅助。
- 文本统一经过 recorder 截断（`MaxCapturedTextChars`）。

### 5.2 `AgentFactory` 接线

当前流程：`factory.CreateAsync(provider, model)` 得到 `chatClient`，然后用于 QA runtime 与 `AsAIAgent`。

调试开启时做**一次包装**：

```csharp
var debugEnabled = AgentDebugModeHelper.IsEnabled(settings.Debug); // settings.Debug.Enabled || RACKAGENT_DEBUG=1
IChatClient effectiveClient = debugEnabled
    ? new RecordingChatClient(chatClient)
    : chatClient;

// QA 分支
var qaRuntime = await _qaRuntimeFactory.CreateAsync(effectiveClient, captionClient, settings, ct);
// _qaRuntimeFactory 内部把 engine.ChatClient 设为 effectiveClient，
// 因此 KnowledgeQaRetriever/TreeNavigator 的调用也会被 RecordingChatClient 捕获
var qaAgent = effectiveClient.AsAIAgent(options);

// 普通模式分支
_qaRuntimeFactory.ConfigureForNormalMode(effectiveClient, settings);
var agent = effectiveClient.AsAIAgent(name: "RackAgent", instructions: settings.SystemPrompt, tools: tools);
```

- **不要包装两次**（runtimeFactory 或 AgentService 中不要再次包装）。
- `ConfirmingAIFunction` 构造、工具集合包装保持原样，不新增工具包装器。
- 非调试模式保持现有 `chatClient` 和所有调用路径完全不变。

### 5.3 `AgentService` 回合记录

在 `SendAsync` / `SendKnowledgeQaAsync` / `StreamAgentUpdatesAsync` 中：

1. 判断 `AgentDebugModeHelper.IsEnabled(_settings.Debug)`；开启则 `var recorder = DebugStore.BeginTrace(input, mode, BuildConfigSnapshot())`，设置 `AgentDebugContext.Current = recorder`。
2. 记录 `AgentEventTrace`：
   - `Status` 事件、AssistantText 增量（`Action` 或记录在 progress 包装处；优先在 `StreamAgentUpdatesAsync` 直接旁路记录 `update`，避免只看到 UI 转换后的文本）；
   - `ToolCall` / `ToolResult`（来自 `FunctionCallContent/FunctionResultContent` 更新，与现有 UI 事件同时记录）；
   - `Error` 事件；
   - `QaSources` 事件：记录 `Kind="QaSources"` 与来源摘要列表（`$"[{Rank}] {DocTitle} · {SectionPath}"`）。
3. 零命中 QA 分支：记录 `Status="zero_hit"`、`FinalOutput=固定拒答`、无 `ModelCalls`（因为未调用模型）。
4. 正常完成：`FinalOutput` 为本轮所有 AssistantText 拼接；`Status=Completed`。
5. 异常/取消：`Status=Error/Cancelled`，保留已收集的 `ModelCalls` 与 `Events`，记录 `Error`；`finally` 中 `DebugStore.Complete(trace)`、清空 `AgentDebugContext.Current`。
6. `BuildConfigSnapshot()`：
   - `_settings` 中的模式、SystemPrompt、Temperature/MaxOutputTokens；
   - `_runOptions.Temperature` / `_runOptions.MaxOutputTokens`（经 `ModelCapabilities.Build` 收敛后的实际值；推理模型 temperature 为 null）；
   - `CurrentModel` 显示名；
   - `_toolRegistry.ToolSets` 快照（Id/DisplayName/Enabled/RequireConfirmation/Status/ToolNames），QA 模式下仍记录设置中的工具集配置但注意注明 QA 未挂载工具（实际请求 `ChatOptions.Tools` 为空）。
7. Agent 未就绪（`_runtime is null`）直接发送 Error 的场景：调试开启时也可记录一条仅含 Input/Error 的 trace（可选，方便排查）。

### 5.4 `AgentDebugContext` / `AgentDebugRecorder` / `AgentDebugStore`

- `AgentDebugContext`：`AsyncLocal<AgentDebugRecorder?>`，`AgentService.SendAsync` 设置与清理；`RecordingChatClient` 和 `AgentService` 事件记录共用。
- `AgentDebugRecorder`：单轮可变记录器（锁保护，UI 取快照时复制），提供 `NextModelCallIndex`、`SnapshotChatOptions`、`CaptureText`（截断并置 `Truncated`）、`AddEvent`、`Finish`。
- `AgentDebugStore`（宿主单例）：
  - `MaximumTraces` 读取当前生效的 `AgentDebugOptions.MaxTracesInMemory`（设置更新时同步；环境变量覆盖时使用默认/设置上限）；
  - `BeginTrace(...)` 创建并加入列表；`Complete(trace)` 将状态置为完成，超过上限淘汰最旧；
  - `List()` 返回倒序快照列表（TraceId、时间、模式、输入摘要、状态、耗时、模型调用数）；
  - `TryGet(traceId)` 返回快照供窗口展示/导出；
  - `Clear()`、`ExportJson(trace)`（手动导出时序列化）；
  - 可选 `TraceUpdated` 事件用于窗口刷新列表；
  - 不写磁盘。

---

## 6. 生命周期、隐私与性能

1. **默认关闭**；设置页与调试窗口显示敏感数据提示。
2. **仅内存**：`AgentDebugStore` 环形缓冲，默认保留 20 轮；应用退出清空；不写入 `knowledge/`、`conversations/`、`settings.json`、SQLite、`AgentSession`。
3. **手动导出 JSON**：用户选路径导出；内容含提示词/工具结果，界面提示敏感信息。
4. **不记录**：API Key、Authorization、Provider 凭证、图片二进制；`DataContent` 只记 mediaType 与长度；`ChatOptions` 只记白名单字段。
5. **截断**：单字段超过 `MaxCapturedTextChars` 截断并置 `Truncated=true`；整条 trace 不因单字段超长崩溃。
6. **零行为影响**：
   - 调试关闭：不创建 wrapper、不创建 recorder、不分配 trace；
   - 调试开启：`RecordingChatClient` 只观察并原样转发，不改变流式更新顺序、异常/取消语义；
   - 不改变 `QaHistoryFilters`、`SessionJson` 证据过滤或 `PersistedMessage.Sources`。
7. **MAF 升级**：`RecordingChatClient` 基于 `IChatClient` 稳定接口；消息来源标注和内容类型（FunctionCall/Result/Reasoning/Usage）在 MAF/M.E.AI 升级时回归。

---

## 7. 界面设计

### 7.1 入口

- 设置窗口新增「调试」Tab：开关、敏感提示、内存/文本上限、`打开调试窗口…`。
- 主窗口标题栏：调试开启时显示 `调试` 按钮（普通模式与 QA 模式都显示）。
- 每轮助手消息/错误消息下方：若本轮存在内存 trace，显示临时链接 `查看本轮调试`。`ChatMessageViewModel.DebugTraceId` 仅内存有效，不写入 `PersistedMessage`；重启应用后失效。

### 7.2 `AgentDebugWindow`

布局：

```text
┌ Agent 调试 ──────────────────────────────────────────────────────────────┐
│ [刷新] [复制当前] [导出 JSON…] [清空] [关闭]                               │
│ 提示：调试数据仅保存在本进程内存，包含问题/提示词/工具调用结果等敏感信息。   │
├──────────────────────────┬───────────────────────────────────────────────┤
│ Trace 列表（最近 N 条）    │ 详情头部                                      │
│ 10:42:15 知识库 命中 3.2s │ 模式: 知识库问答 | 状态: 完成 | 耗时: 3.2s       │
│ 10:40:31 普通 完成 1.2s   │ 模型调用: 3 | 工具事件: 2 | 错误: 0             │
│ 10:39:02 普通 错误 0.1s   │ ┌ 概览 | 模型调用 | 原始 JSON ┐                 │
└──────────────────────────┴───────────────────────────────────────────────┘
```

**Tab 1：概览**

- 输入、最终输出、状态、模式、模型显示名、总耗时。
- 配置快照：SystemPrompt、Temperature 请求值/实际值、MaxOutputTokens、工具集/工具配置列表；QA 模式标注“知识库问答模式：未挂载通用工具”。
- 事件时间线：按顺序显示 `Status / AssistantText / ToolCall / ToolResult / Error / QaSources`，工具事件高亮；最后一个事件后显示最终输出与错误。
- 零命中：显示固定拒答文案、模型调用数 0。

**Tab 2：模型调用**

- 调用列表（Index、流式/非流式标签、耗时、首字耗时、错误/取消标记）；点击展开详情：
  - **实际请求 messages**：逐条显示 role、AuthorName、来源标注（如 AIContextProvider/ChatHistory/External）、正文；`FunctionCallContent`/`FunctionResultContent` 以不同颜色/卡片显示名称、参数、结果；QA 注入消息标注“AI 上下文注入（不进入会话）”。
  - **ChatOptions**：Instructions（折叠显示）、Temperature、MaxOutputTokens、Tools（工具名/描述列表；QA 为 0 个）、ResponseFormat。
  - **模型响应**：正文、reasoning（可折叠）、FunctionCall/FunctionResult 内容、Usage、错误/取消、耗时。
- QA 模式下，树导航调用会以 **非流式调用** 形式出现（system/user prompt 中可见候选目录节点），生成调用以 **流式调用** 形式出现（messages 中可见 `[资料 n]` 证据与图片 ID/描述）。普通模式下工具循环会表现为多次流式调用：第一次响应包含 FunctionCall，后续调用 messages 中包含 tool result 消息。

**Tab 3：原始 JSON**

- 当前 trace 的完整 JSON 只读文本，可复制/导出；无密钥、无图片字节。

交互细节：

- 选中列表项后展示快照；窗口打开期间允许手动刷新列表；长文本用只读 `TextBox`（自动换行/滚动）方便复制。
- 导出 JSON 使用 `SaveFileDialog`，默认文件名 `rackagent-debug-{yyyyMMdd-HHmmss}-{traceId}.json`。
- 无 trace 时显示空态说明；清空需确认。

---

## 8. 文件改动清单

| 文件 | 改动 |
|---|---|
| `RackAgent/Models/AgentDebugOptions.cs`（新） | 调试配置 + `Clone()`/`Validate()` |
| `RackAgent/Models/AppSettings.cs` | 顶层 `Debug` 属性；`Clone()` 复制 |
| `RackAgent/appsettings.json` | 增加 `RackAgent.Debug` 默认节 |
| `RackAgent/Services/SettingsStore.cs` | 缺少 `Debug` 节时继承默认；读取容错 |
| `RackAgent/ViewModels/SettingsViewModel.cs`、`Views/SettingsWindow.xaml` | 全局「调试」Tab，保存保留/校验 `Debug` |
| `RackAgent/Diagnostics/AgentDebugModels.cs`（新） | 第 4 节精简 DTO |
| `RackAgent/Services/AgentDebugModeHelper.cs`（新） | `IsEnabled(AgentDebugOptions)`：设置开关或 `RACKAGENT_DEBUG=1` |
| `RackAgent/Services/AgentDebugContext.cs`（新） | `AsyncLocal<AgentDebugRecorder?>` |
| `RackAgent/Services/AgentDebugRecorder.cs`（新） | 单轮记录、ChatOptions 白名单快照、文本截断、事件追加、完成 |
| `RackAgent/Services/AgentDebugStore.cs`（新） | 内存环形缓冲、列表/详情快照、清空、导出 JSON |
| `RackAgent/Services/RecordingChatClient.cs`（新） | 透明包装 `IChatClient`，捕获非流式/流式调用与响应内容 |
| `RackAgent/Services/AgentFactory.cs` | 调试开启时包装一次 `effectiveClient`，用于 QA runtime/engine 与 `AsAIAgent`；普通模式与 QA 模式共用；工具/确认包装保持原样 |
| `RackAgent/Services/AgentService.cs` | `SendAsync` 创建/结束 trace；设置 `AgentDebugContext.Current`；记录输入、模式、配置快照、Agent 事件、最终输出、零命中、错误/取消 |
| `RackAgent/Services/KnowledgeQaRuntimeFactory.cs` | 接收 `effectiveClient` 设置 `engine.ChatClient`（现有逻辑基本不变，仅确保包装后的 client 传入） |
| `RackAgent/Services/IDialogService.cs`、`Views/DialogService.cs` | 增加 `ShowAgentDebugAsync(string? traceId = null)` |
| `RackAgent/ViewModels/AgentDebugViewModel.cs`（新） | trace 列表/选中详情/复制/导出/清空/刷新命令 |
| `RackAgent/Views/AgentDebugWindow.xaml(.cs)`（新） | 全局调试窗口（概览/模型调用/原始 JSON） |
| `RackAgent/ViewModels/ChatMessageViewModel.cs`、`MainViewModel.cs` | 内存 `DebugTraceId`（非持久化）；发送开始/结束挂到助手或错误消息；`MainWindow` 显示“查看本轮调试” |
| `RackAgent/Views/MainWindow.xaml(.cs)` | 标题栏全局 `调试` 按钮（调试开启时可见） |
| `RackAgent/App.xaml.cs` | 注册 `AgentDebugStore`、`AgentDebugViewModel` |

**不改：**

- `RackAgent.KnowledgeQa` 内所有检索/树导航/存储代码；
- `ConfirmingAIFunction.cs`；
- 会话持久化格式、`QaHistoryFilters`、`AgentSession` 行为。

---

## 9. 测试与验收（计划）

### 9.1 自动化测试

1. **调试关闭零影响**
   - `Debug.Enabled=false`：`AgentFactory` 不包装 `IChatClient`；不产生 trace；普通模式工具、QA 证据注入/过滤、现有测试全部不变。
2. **普通模式采集（假 `IChatClient`）**
   - 文本回复：trace 含 `Mode=Normal`、`Input`、配置快照（SystemPrompt、实际 temperature/max tokens、工具配置）、`ModelCalls[1]` 的最终 messages（instructions/历史/用户问题）、ChatOptions、`ResponseText`、`Events`、`FinalOutput`、`Completed`。
   - 工具调用：假模型返回 `FunctionCallContent`，工具执行后返回最终文本（多轮模型调用）；断言 trace 记录：
     - 第一轮 `ResponseContents` 中的工具名/参数/CallId；
     - Agent 事件 `ToolCall`/`ToolResult`；
     - 后续 `ModelCalls` 的 messages 中包含工具结果（及确认拒绝时的拒绝文案）；
     - 最终输出。
   - 模型异常/取消：`Status=Error/Cancelled`，保留已有调用/事件/部分文本。
3. **QA 模式采集**
   - 命中问题：同一 `RecordingChatClient` 记录非流式导航调用（prompt 含目录级节点、响应为模型 JSON）与流式生成调用（messages 含 `[资料 n]`、父块、图片 ID/描述）；`Events` 含 `Status`/`AssistantText`/`QaSources`；`FinalOutput` 正确；`SessionJson` 仍不含证据原文。
   - 零命中：`Status=ZeroHit`，`ModelCalls` 为空（或仅包含导航空选择调用；无生成调用），`FinalOutput` 为固定拒答；`Events` 不含 `QaSources`。
4. **安全与存储**
   - 导出的 JSON 不含 API Key；`DataContent` 只有 mediaType/长度；`ChatOptions` 无敏感扩展字段；不生成 `knowledge/`/会话文件内容；重启后 `AgentDebugStore` 为空。
5. **配置**
   - 旧 settings.json 无 `Debug` 继承 appsettings 默认（`Enabled=false`）；保存其他页后 `Debug` 不丢；数值越界校验失败不保存/不关窗；`AppSettings.Clone()` 深拷贝。
6. **容量限制**
   - 超过 `MaxTracesInMemory` 后只保留最新 N 条；超过 `MaxCapturedTextChars` 截断且 `Truncated=true`。
7. **UI 冒烟**
   - `AgentDebugWindow` 可在 STA 构造；无 trace 空态；普通模式 trace 与 QA trace 在“模型调用”中均正确显示；工具事件高亮；复制/导出按钮不抛异常；调试关闭时主窗口不显示 `调试` 入口。

### 9.2 真实联调验收

- 使用真实模型：
  1. 普通模式开启工具调用：调试窗口能看到系统提示词、工具 schema、模型返回的 FunctionCall、工具结果、后续模型调用与最终回答。
  2. 知识库问答模式：调试窗口能看到非流式导航调用的 prompt/JSON 回复、流式生成调用中的 `[资料 n]` 证据、图片 ID/描述、最终回复与 `QaSources` 事件。
  3. 零命中问题：模型调用中无生成调用，状态为零命中。
  4. 导出的 JSON 结构完整、无密钥。

---

## 10. 实施顺序

1. `AgentDebugOptions` + `AppSettings` / `appsettings.json` / `SettingsStore` / `SettingsViewModel` / 设置页「调试」Tab + 测试。
2. `AgentDebugModels`、`AgentDebugContext`、`AgentDebugRecorder`、`AgentDebugStore`、`AgentDebugModeHelper`。
3. `RecordingChatClient` + `AgentFactory` 单次包装 + `AgentService` 回合/事件/配置快照/状态采集 + 测试（普通模式及 QA 模式）。
4. `AgentDebugViewModel` + `AgentDebugWindow` + `IDialogService` + 主窗口入口/消息调试链接 + UI 冒烟测试。
5. 真实模型联调 + Release 构建验证。

---

## 11. 已知限制与后续可选扩展

1. 首期不提供知识库内部检索决策细节（BM25、候选过滤、树导航解析结果、证据跳过原因）；如排查需要，后续可在不改变本架构的前提下增加少量可选摘要字段（query、候选 docId 列表、选中的 nodeId/sectionPath）。
2. 首期不结构化记录工具确认弹窗允许/拒绝；工具拒绝文案会体现在模型请求/响应的 tool result 消息中。需要时可通过装饰 `IToolConfirmationService` 轻量补充。
3. 首期不记录入库过程中的树生成/caption 模型调用（因为导入不在 Agent 回合 trace 内）；后续可将 `RecordingChatClient` 的 recorder 上下文扩展到入库作业。
4. QA 导航调用与生成调用通过“非流式/流式 + 调用顺序 + 内容”区分，首期不添加显式阶段标签；如需精确分组可后续加一个 `AsyncLocal` 阶段标记。
