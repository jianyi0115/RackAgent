# 知识库问答调试模式设计稿

> **状态：设计稿，尚未实现。** 本文只描述“开发者调试模式”的方案、数据采集边界与界面设计，不代表代码中已存在相关实现。

目标：让开发人员在本地看到一轮知识库问答的完整过程——**查询如何构建、候选文档如何产生、树导航每层发了什么提示词和拿到什么回复、证据如何装配、最终发给生成模型的完整上下文是什么**。

---

## 1. 范围

### 1.1 一期范围（在线问答）

默认关闭；开启后记录一轮 QA 请求的以下内容：

1. 本轮原始输入、最近追问缓冲、最终检索 query（`QaQueryBuilder` 的输入输出）。
2. 当前知识库配置快照与候选文档：存储模式、`ModuleFilter`、`TopKChapters`、`MaxCandidateDocs`、`MaxNavigationDepth`、`MaxNodesPerLevel`、`RecentTurns`。
3. BM25 初筛（`sqlite_bm25` 时）：查询 tokens、实际 `MATCH` 表达式（已加引号的安全表达式）、命中文档及顺序；非 BM25 时的全部候选文档。
4. 树导航过程（逐文档、逐层）：
   - 该层 frontier 节点列表（`nodeId/title/sectionPath/summary/locator/isLeaf/charCount`）。
   - 发送给导航模型的 system/user 提示词原文。
   - 模型原始响应文本、耗时、是否重试（第几次尝试）。
   - 解析后的 `drillDown/answerNodes/reason`、被忽略的非法 ID、降级/词面回退原因。
5. 证据装配：
   - 全部导航命中以及最终选入来源的叶子节点（rank、docId/nodeId、章节路径、定位符、父块字符数、图片 ID 与 caption）。
   - 因 `TopKChapters`、`MaxEvidenceChars`、父块缺失/过大而跳过的条目及原因。
   - 最终证据总字符数、是否 `Degraded`。
6. 提示词与最终请求：
   - `KnowledgeQaPrompts.Instructions`、`ContextPrompt`、`CitationsPrompt`。
   - `ToDisplaySource` 生成的结构化来源（`QaSources` 事件内容）。
   - `TextSearchProvider` 注入前的资料列表预览（每条 `TextSearchResult` 的 `SourceName/SourceLink/Text`）。
   - **生成模型实际收到的最终消息与选项**：由 `RecordingChatClient` 在 `Agent.RunStreamingAsync` 调用处截获，包含 `TextSearchProvider` 注入后的资料消息、会话历史、本轮问题、`ChatOptions.Instructions/Tools/Temperature/MaxOutputTokens` 等。
   - 模型流式回复全文、错误/取消信息、首字耗时与总耗时。
7. 结果摘要：是否零命中固定拒答、是否成功发出 `QaSources`、是否出现检索错误，以及每阶段耗时与导航调用次数。

### 1.2 二期扩展（入库调试，本次先设计接口）

入库过程中同样使用模型，后续可复用同一套 trace 机制记录：

- 解析统计（页数、段落数、扫描件检测、图片数量、过滤/去重数量）。
- 树生成提示词/原始响应/校验错误/重试次数/程序化修补。
- Caption 提示词/响应/失败警告。

一期先不实现入库调试 UI，但 trace 数据模型预留 `TraceKind = QaIngest` 与通用 `Timeline/Steps`。

### 1.3 非目标

- 不做断点调试、不做模型调用重放/回放、不做远程上报。
- 不把调试数据发给任何模型。
- 不写入知识库目录、不写入会话 JSON、不改变 `AgentSession` 历史行为。
- 不记录 API Key、Authorization Header、凭证文件内容。
- 不在普通模式（`KnowledgeQa.Enabled=false`）启用采集或包装 `IChatClient`。

---

## 2. 关键设计决策

| 编号 | 决策 | 理由 |
|---|---|---|
| DD1 | 调试数据只保存在进程内存（有上限的环形缓冲） | 提示词包含用户问题、文档原文和模型回复，属于敏感数据；不能默认写入会随包发布的 `knowledge/` 目录，也不能污染会话文件 |
| DD2 | 生成模型请求必须通过包装 `IChatClient` 截获真实发送内容 | `TextSearchProvider` 的注入发生在 MAF 内部，手工拼接一份“预期提示词”可能与实际发送不一致；截获 `Agent.RunStreamingAsync` 实际调用才能看到最终 messages/options |
| DD3 | 树导航提示词在 `TreeNavigator` 内直接记录 | 导航由 `IChatClient.GetResponseAsync` 直接调用，提示词由 `TreeNavigator.BuildPrompt` 构造；直接记录最准确，也能记录重试、原始响应与解析结果 |
| DD4 | 调试关闭时不创建 wrapper、不分配 trace、不走额外分支 | `Enabled=false` 时对普通模式和 QA 模式零行为变化、近似零开销 |
| DD5 | 每条 trace 只绑定一轮请求，且不进入 `AgentSession` | 证据注入过滤仍然由 `QaHistoryFilters` 保证；调试 trace 不参与模型上下文 |
| DD6 | 手动导出 JSON，不自动落盘 | 开发者需要时可导出排查；默认不产生磁盘残留。导出前界面提示包含敏感原文 |
| DD7 | 只记录白名单字段 | `ChatOptions.AdditionalProperties`、Provider 配置、凭证不整体序列化；`DataContent` 只记录 mediaType/长度，不记录图片字节 |

---

## 3. 配置设计

### 3.1 `KnowledgeQaDebugOptions`（新增，宿主 `RackAgent/Models/KnowledgeQaDebugOptions.cs`）

```csharp
public sealed class KnowledgeQaDebugOptions
{
    public bool Enabled { get; set; } = false;             // 默认关闭
    public int MaxTracesInMemory { get; set; } = 20;       // 1..100，内存保留的 trace 数
    public int MaxCapturedTextChars { get; set; } = 200000; // 单条 trace 单个字段上限，超出标记 truncated
}
```

挂到 `KnowledgeQaOptions`：

```csharp
public KnowledgeQaDebugOptions Debug { get; set; } = new();
```

同步修改点（沿用现有“设置保存陷阱”清单）：

- `KnowledgeQaOptions.Clone()` 复制 `Debug.Clone()`；`Validate()` 校验 `MaxTracesInMemory ∈ [1,100]`、`MaxCapturedTextChars >= 1000`。
- `KnowledgeQaDebugOptions.Clone()`。
- `RackAgent/Models/AppSettings.cs`：`AppSettings.Clone()` 已通过 `KnowledgeQa.Clone()` 自动覆盖；无需额外字段。
- `RackAgent/Services/SettingsStore.cs`：旧用户设置没有 `Debug` 字段时继承 appsettings 默认（属性初始化器会给出默认值，但若管理默认改过仍需按现有 `EnsureKnowledgeQa` 思路保证）；归一化 `Enabled` 不涉及字符串。
- `RackAgent/appsettings.json` 增加 `KnowledgeQa.Debug` 默认节（`Enabled=false`）。
- `RackAgent/ViewModels/SettingsViewModel.cs`：保留整个 `_knowledgeQa` 对象并在保存时带入 `Debug`；UI 增加开关。
- `RackAgent/Services/KnowledgeQaRuntimeFactory.cs`：`Map()` 把 `Debug.Enabled/MaxTracesInMemory/MaxCapturedTextChars` 映射到 `KnowledgeQaEngineOptions`。

### 3.2 可选环境变量覆盖

为方便开发/自动化测试，支持 `RACKAGENT_KNOWLEDGE_DEBUG=1` 临时强制开启（优先级高于设置，仅进程内生效；不会写回设置文件）。生产默认不设置。

---

## 4. 调试数据模型

放在 `RackAgent.KnowledgeQa/Diagnostics/KnowledgeQaDebugModels.cs`，全部为可 JSON 序列化的普通 DTO（camelCase）。

```csharp
public enum KnowledgeQaDebugTraceKind { QaTurn, QaIngest }

public sealed class KnowledgeQaDebugTrace
{
    public string TraceId { get; set; } = Guid.NewGuid().ToString("N");
    public KnowledgeQaDebugTraceKind Kind { get; set; } = KnowledgeQaDebugTraceKind.QaTurn;
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset FinishedAt { get; set; }
    public long DurationMs { get; set; }
    public string Status { get; set; } = "running"; // running | completed | zero_hit | error | cancelled
    public string Input { get; set; } = string.Empty;
    public string RetrievalQuery { get; set; } = string.Empty;
    public string? Error { get; set; }
    public bool Truncated { get; set; }

    public DebugOptionsSnapshot Options { get; set; } = new();
    public QueryTrace Query { get; set; } = new();
    public CandidateTrace Candidates { get; set; } = new();
    public List<NavigationTrace> Navigations { get; set; } = new();
    public EvidenceTrace Evidence { get; set; } = new();
    public InjectionTrace Injection { get; set; } = new();
    public GenerationTrace? Generation { get; set; }
    public List<TraceStep> Steps { get; set; } = new();        // 时间线/耗时
    public List<string> Warnings { get; set; } = new();
}
```

各子结构：

```csharp
public sealed class DebugOptionsSnapshot
{
    public string StorageType { get; set; } = "json";
    public int TopKChapters { get; set; }
    public int MaxCandidateDocs { get; set; }
    public int MaxNavigationDepth { get; set; }
    public int MaxNodesPerLevel { get; set; }
    public int RecentTurns { get; set; }
    public string? ModuleFilter { get; set; }
    // 只记录显示名/ID，不含 BaseUrl 凭证；如需可记 Model 显示文本
    public string? ModelDisplay { get; set; }
}

public sealed class QueryTrace
{
    public string OriginalInput { get; set; } = string.Empty;
    public List<string> RecentUserInputs { get; set; } = new();
    public int RecentTurns { get; set; }
    public string BuiltQuery { get; set; } = string.Empty;
}

public sealed class CandidateTrace
{
    public string StorageType { get; set; } = "json";
    public string? ModuleFilter { get; set; }
    public List<string> Bm25Tokens { get; set; } = new();
    public string? Bm25MatchExpression { get; set; }
    public List<CandidateDocTrace> Documents { get; set; } = new();
    public List<string> ExcludedDocIds { get; set; } = new(); // 非 ready/非 active/模块过滤掉
}

public sealed class CandidateDocTrace
{
    public string DocId { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string? Version { get; set; }
    public string? ModuleName { get; set; }
    public string? Summary { get; set; }
    public bool IsActive { get; set; }
    public int Order { get; set; }
    public string Source { get; set; } = "catalog"; // bm25 | catalog
    public double? Bm25Score { get; set; }         // 如能取得；否则仅名次
}

public sealed class NavigationTrace
{
    public string DocId { get; set; } = string.Empty;
    public string DocTitle { get; set; } = string.Empty;
    public int Depth { get; set; }
    public int Attempt { get; set; }                // 1 或 2（重试）
    public List<NavigationFrontierNode> Frontier { get; set; } = new();
    public string SystemPrompt { get; set; } = string.Empty;
    public string UserPrompt { get; set; } = string.Empty;
    public string RawResponse { get; set; } = string.Empty;
    public List<string> DrillDown { get; set; } = new();       // 解析后且已做白名单过滤
    public List<string> AnswerNodes { get; set; } = new();
    public List<string> IgnoredIds { get; set; } = new();
    public string? Reason { get; set; }
    public string? ParseError { get; set; }
    public bool Degraded { get; set; }
    public bool UsedLexicalFallback { get; set; }
    public long DurationMs { get; set; }
}

public sealed class NavigationFrontierNode
{
    public string NodeId { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string SectionPath { get; set; } = string.Empty;
    public string Summary { get; set; } = string.Empty;
    public string LocatorKind { get; set; } = "page";
    public int LocatorStart { get; set; }
    public int LocatorEnd { get; set; }
    public int CharCount { get; set; }
    public bool IsLeaf { get; set; }
}

public sealed class EvidenceTrace
{
    public bool Degraded { get; set; }
    public string? DegradedReason { get; set; }
    public List<EvidenceSourceTrace> Selected { get; set; } = new();
    public List<SkippedEvidenceTrace> Skipped { get; set; } = new();
    public int TotalChars { get; set; }
}

public sealed class EvidenceSourceTrace
{
    public int Rank { get; set; }
    public string DocId { get; set; } = string.Empty;
    public string NodeId { get; set; } = string.Empty;
    public string DocTitle { get; set; } = string.Empty;
    public string? DocVersion { get; set; }
    public string? ModuleName { get; set; }
    public string SectionPath { get; set; } = string.Empty;
    public string LocatorKind { get; set; } = "page";
    public int LocatorStart { get; set; }
    public int LocatorEnd { get; set; }
    public string Text { get; set; } = string.Empty;
    public int TextLength { get; set; }
    public List<string> ImageIds { get; set; } = new();
    public List<EvidenceImageTrace> Images { get; set; } = new();
    public string? Reason { get; set; }
}

public sealed class EvidenceImageTrace
{
    public string ImageId { get; set; } = string.Empty;
    public string StoragePath { get; set; } = string.Empty;
    public string? Caption { get; set; }
    public int? PageNo { get; set; }
}

public sealed class SkippedEvidenceTrace
{
    public string DocId { get; set; } = string.Empty;
    public string NodeId { get; set; } = string.Empty;
    public string Reason { get; set; } = string.Empty; // topk | budget | too_large | missing_parent | empty_text
    public int TextLength { get; set; }
}

public sealed class InjectionTrace
{
    public string Instructions { get; set; } = string.Empty;
    public string ContextPrompt { get; set; } = string.Empty;
    public string CitationsPrompt { get; set; } = string.Empty;
    public List<InjectedResultTrace> Results { get; set; } = new();
    public List<KnowledgeQaSource> DisplaySources { get; set; } = new();
}

public sealed class InjectedResultTrace
{
    public string SourceName { get; set; } = string.Empty;
    public string SourceLink { get; set; } = string.Empty;
    public string Text { get; set; } = string.Empty;
}

public sealed class GenerationTrace
{
    public List<GenerationCallTrace> Calls { get; set; } = new();
}

public sealed class GenerationCallTrace
{
    public int Index { get; set; }
    public bool Streaming { get; set; }
    public List<DebugMessageTrace> Messages { get; set; } = new();
    public DebugChatOptionsTrace Options { get; set; } = new();
    public string ResponseText { get; set; } = string.Empty;
    public string? Error { get; set; }
    public bool Cancelled { get; set; }
    public long DurationMs { get; set; }
    public long? FirstTokenMs { get; set; }
}

public sealed class DebugMessageTrace
{
    public string Role { get; set; } = string.Empty;
    public string? AuthorName { get; set; }
    public string? Text { get; set; }
    public string? MessageSource { get; set; } // 如 AIContextProvider/ChatHistory/External，可选
    public List<DebugContentTrace> Contents { get; set; } = new();
}

public sealed class DebugContentTrace
{
    public string Type { get; set; } = "text"; // text | functionCall | functionResult | data | reasoning | ...
    public string? Text { get; set; }
    public string? Name { get; set; }
    public string? MediaType { get; set; }
    public int? DataLength { get; set; }
}

public sealed class DebugChatOptionsTrace
{
    public string? Instructions { get; set; }
    public float? Temperature { get; set; }
    public int? MaxOutputTokens { get; set; }
    public List<string> ToolNames { get; set; } = new();
    public string? ResponseFormatType { get; set; }
}

public sealed class TraceStep
{
    public int Index { get; set; }
    public string Name { get; set; } = string.Empty;
    public DateTimeOffset StartedAt { get; set; }
    public long DurationMs { get; set; }
    public string? Detail { get; set; }
}
```

> 说明：`DebugMessageTrace` 中 `DataContent` 不记录原始字节，`MessageSource` 可通过 `GetAgentRequestMessageSourceType()/GetAgentRequestMessageSourceId()` 辅助标注，便于开发者确认哪些是 TextSearchProvider 注入、哪些来自 ChatHistory。

---

## 5. 采集架构与埋点

### 5.1 总体流程

```text
AgentService.SendAsync (QA 分支)
  │
  ├─ DebugStore.BeginTrace(input, options) -> trace (仅 Debug.Enabled)
  │    └─ runtime.AttachTrace(trace) / 在 try..finally 中结束
  │
  ├─ QaQueryBuilder.Build(...)
  │    └─ trace.Query 记录原始输入/最近追问/最终 query
  │
  ├─ KnowledgeQaRuntime.RetrieveAsync(query)
  │    └─ KnowledgeQaRetriever.RetrieveAsync
  │         ├─ trace.Candidates（BM25 tokens/表达式/候选顺序）
  │         ├─ 每个候选：TreeNavigator.NavigateAsync
  │         │     └─ 每层：记录 frontier/prompt/raw response/解析/重试/降级
  │         └─ 证据装配：trace.Evidence（选入/跳过/预算）
  │
  ├─ SetEvidence -> TextSearchProvider 注入
  │    └─ trace.Injection 记录每个 TextSearchResult 文本；GetInjectedResults 时截获
  │
  ├─ RecordingChatClient（仅调试模式包装生成用 IChatClient）
  │    └─ 记录 Agent.RunStreamingAsync 实际发出的 messages + ChatOptions + 流式回复
  │
  ├─ 零命中：trace.Status = "zero_hit"，无 Generation
  ├─ 结束成功：trace.Injection.DisplaySources = QaSources 内容
  └─ finally：trace.Finish() -> DebugStore.Complete(trace)；runtime.ClearTrace()
```

### 5.2 逐文件埋点清单

| 文件 | 改动 |
|---|---|
| `RackAgent.KnowledgeQa/Diagnostics/KnowledgeQaDebugModels.cs`（新） | 上述 DTO + `TruncateIfNeeded` 辅助（按 `MaxCapturedTextChars` 截断并标记 `Truncated`） |
| `RackAgent.KnowledgeQa/Diagnostics/IKnowledgeQaDebugSink.cs`（新） | 可选接口：`IsEnabled`、`BeginTrace`、`Attach...` 或直接在 `KnowledgeQaEngine` 上提供 `ActiveTrace` 访问；推荐显式传入 `KnowledgeQaDebugRecorder?` 参数 |
| `RackAgent.KnowledgeQa/KnowledgeQaEngine.cs` | `KnowledgeQaEngineOptions` 增加 `DebugEnabled/MaxCapturedTextChars`；`KnowledgeQaEngine` 可持有 `Func<KnowledgeQaDebugRecorder?>? CurrentTraceProvider`（由宿主 runtime 设置），或 retriever/navigator 显式接收 recorder |
| `RackAgent.KnowledgeQa/Retrieval/KnowledgeQaRetriever.cs` | 记录 `QueryTrace`、`CandidateTrace`（BM25 调用的 tokens/表达式/结果、非 BM25 全量候选与排除原因）、证据装配 `EvidenceTrace`（selected/skipped/totalChars/degraded）；导航异常/零命中写入 `Status` |
| `RackAgent.KnowledgeQa/Retrieval/TreeNavigator.cs` | `NavigateAsync` 增加可选 `KnowledgeQaDebugRecorder? trace` 参数；`RequestNavigationAsync` 记录每次 attempt 的 Depth/Frontier/SystemPrompt/UserPrompt/RawResponse/解析结果/ParseError/Duration；词面回退与深度降级写 `UsedLexicalFallback/Degraded` |
| `RackAgent.KnowledgeQa/Retrieval/KnowledgeQaDebugRecorder.cs`（新） | 线程安全的单轮 recorder：`RecordQuery`、`RecordCandidates`、`AddNavigation`、`RecordEvidence`、`RecordInjection`、`AddGenerationCall`、`AddStep`、`AddWarning`、`Finish`；内部限制文本长度 |
| `RackAgent/Services/KnowledgeQaRuntime.cs` | 提供 `BeginTrace/CompleteTrace`、`CurrentTrace`；`GetInjectedResults()` 在返回前把每个 `TextSearchResult` 与最终 `KnowledgeQaSource` 写入 trace；`FormatInjectedText` 可记录图片列表预览 |
| `RackAgent/Services/RecordingChatClient.cs`（新） | 装饰 `IChatClient`：`GetResponseAsync` 与 `GetStreamingResponseAsync` 均透传；调用前快照 messages（只读拷贝）与 whitelist ChatOptions；流式累积 `Text`/reasoning；记录首字/总耗时、异常、取消；回调写入 `KnowledgeQaRuntime.CurrentTrace`；不改变任何返回内容 |
| `RackAgent/Services/AgentFactory.cs` | QA 分支且 `DebugEnabled` 时用 `new RecordingChatClient(chatClient, qaRuntime)` 构造 `AsAIAgent(options)`；非调试/普通模式保持原 `chatClient`。导航仍使用 `engine.ChatClient` 原始实例（由 TreeNavigator 自己记录） |
| `RackAgent/Services/AgentService.cs` | `SendKnowledgeQaAsync` 开头创建 trace（若开启），try/finally `CompleteTrace`；零命中/错误/取消状态落 trace；生成 `QaSources` 后写入 `DisplaySources`；**不写入 `AgentSession`/会话文件** |
| `RackAgent/Services/KnowledgeQaDebugStore.cs`（新） | 宿主单例：`List/TryGet/Add/Clear` + 变化事件；用 `MaxTracesInMemory` 做环形淘汰；保存 `knowledgeQaDebugOptions` 只读快照；线程安全（锁/不可变快照） |
| `RackAgent/Services/KnowledgeQaRuntimeFactory.cs` | 映射 Debug 配置到 `KnowledgeQaEngineOptions`；为 runtime 注入 `KnowledgeQaDebugStore`/recorder 工厂 |
| `RackAgent/App.xaml.cs` | 注册 `KnowledgeQaDebugStore`、`KnowledgeQaDebugViewModel`；不改变普通启动流程 |
| `RackAgent/Services/IDialogService.cs`、`Views/DialogService.cs` | 增加 `ShowKnowledgeQaDebugAsync(string? traceId = null)`，展示 `KnowledgeQaDebugWindow` |

### 5.3 记录时机的细节

1. **查询构造**：在 `AgentService.SendKnowledgeQaAsync` 调用 `QaQueryBuilder.Build` 之前记录 `OriginalInput/RecentInputs/RecentTurns`，之后记录 `BuiltQuery`。
2. **候选文档**：在 `KnowledgeQaRetriever.RetrieveAsync` 中计算 `allowed` 后记录被过滤掉的文档及原因（非 ready / 非 active / ModuleFilter 不匹配）；BM25 分支记录 `tokenizer.TokenizeQuery(query)`、`matchExpression`、`ids` 与对应候选顺序；非 BM25 分支记录全量候选并标注 `Source="catalog"`。
3. **树导航**：`TreeNavigator` 每次实际请求模型前记录快照；重试时新增一条 `NavigationTrace`（`Attempt=2`），保留第一次失败原因；解析后被丢弃的非法 nodeId 记入 `IgnoredIds`；降级路径写明确原因（`词面回退：...` / 达到最大深度）。
4. **证据装配**：记录所有导航命中候选与最终选入/跳过的条目；`Text` 为完整父块原文（受 `MaxCapturedTextChars` 上限保护并标记截断），同时记录 `Images` 元数据（Id/Path/Caption/PageNo）便于核对模型看到的图片列表与最终渲染是否一致。
5. **注入预览**：`GetInjectedResults()` 返回前记录每条 `TextSearchResult` 的 `SourceName/SourceLink/Text`（即 `[资料 n]` 头 + 父块 + 可引用图片列表）。
6. **最终生成请求**：`RecordingChatClient` 在 `GetStreamingResponseAsync` 被调用时记录：
   - `messages` 的角色、AuthorName、文本（包含注入的 user 消息、历史问答、本轮问题）；
   - `GetAgentRequestMessageSourceType/Id`（如果可取得）用于标注 `AIContextProvider/ChatHistory/External`；
   - `ChatOptions.Instructions/Temperature/MaxOutputTokens/Tools 名称`；
   - 流式回复文本；若模型返回 reasoning content，记录在独立 content 条目但 UI 默认折叠。
   - 多次调用（如果未来有工具循环）按 `Index` 追加，不覆盖。
7. **零命中与错误**：零命中不调用生成，因此 `Generation=null`，`Status="zero_hit"`；检索网络错误记录 `Error` 和已完成的部分数据；取消记录 `Status="cancelled"`，界面标注“已取消”。

### 5.4 并发与生命周期

- 当前 `AgentService` 用 `_isRunning` 保证同一时刻一轮运行；`RecordingChatClient` 只挂到当前 QA runtime 创建的 Agent 上，不需要全局静态 trace。
- `KnowledgeQaRuntime` 持有本次 `KnowledgeQaDebugRecorder? _activeTrace`；`AgentService.SendKnowledgeQaAsync` 开始/结束时设置/清理；`RecordingChatClient` 通过 runtime 回调写入同一个 recorder。
- `KnowledgeQaDebugStore` 独立于 `KnowledgeQaEngine`；设置保存/重建 Agent 时保留历史 trace（内存中），但新 trace 使用新 runtime 的 recorder。
- 切换会话、重启应用后 trace 不恢复（内存数据，不持久化）；如需要可手动导出。

---

## 6. 安全与隐私

1. 调试默认关闭；设置页开启开关旁显示提示：  
   “调试模式会把用户问题、检索到的文档原文、图片描述、发送给模型的提示词和模型回复保存在本进程内存中；仅用于本地开发排查，请勿在涉密环境开启，导出文件前请确认内容。”
2. 不记录：API Key、Authorization、Provider BaseUrl 中的凭证部分、`credentials.json`、图片二进制；`DataContent` 只记录 `MediaType` 与 `DataLength`。
3. `ChatOptions` 只序列化白名单字段（Instructions/Temperature/MaxOutputTokens/ToolNames/ResponseFormatType），不整体序列化 `AdditionalProperties`。
4. 内存上限：`MaxTracesInMemory` 环形淘汰；单条 trace 每个文本字段按 `MaxCapturedTextChars` 截断并置 `Truncated=true`；仍保留完整结构化字段（长度、ID、耗时）。
5. 不自动写盘。手动“导出 JSON”仅写用户选择的路径；导出内容包含敏感提示词，需在 UI 上二次确认或明确提示。绝不写入 `knowledge/` 目录（避免随 exe 一起发布）。
6. 调试模式不影响：
   - `QaHistoryFilters` 过滤证据消息，`SessionJson` 仍不含证据全文；
   - `QaSources` 事件内容与 `PersistedMessage.Sources`；
   - 普通模式行为。

---

## 7. 界面设计

### 7.1 设置页入口

`SettingsWindow` →「知识库问答」Tab 增加“开发者调试”区块：

- 开关：`开启开发者调试模式`（绑定 `KnowledgeQaDebugEnabled`）。
- 说明：上述敏感数据提示。
- 数值项可选：`内存保留 trace 数`（默认 20，可只读显示，进阶参数在 settings.json）。
- 按钮：`打开调试窗口…`（通过 `IDialogService.ShowKnowledgeQaDebugAsync()`）。
- 主窗口：`KnowledgeQa.Enabled` 时已有的“知识库问答 · 就绪”徽标旁增加一个只在调试开启时显示的 `调试` 小按钮；每轮回答完成后，在来源卡片区域底部增加一个仅内存有效的小链接 `查看本轮调试`（`ChatMessageViewModel.DebugTraceId` 非持久化，重启/重建会话后不显示）。

### 7.2 `KnowledgeQaDebugWindow`

建议独立窗口（沿用现有浅色风格），布局：

```text
┌ 知识库调试 ──────────────────────────────────────────────────────────────┐
│ [刷新] [复制当前] [导出 JSON…] [清空] [关闭]                               │
├──────────────────────┬──────────────────────────────────────────────────┤
│ Trace 列表（最近20条）│ 选中 Trace 详情                                    │
│ 10:42:15 零点校准     │ 状态: 命中 | 耗时: 3.2s | 候选: 1 | 导航调用: 2      │
│  3.2s 命中 无降级     │ 来源: 1 | 字符: 1314 | 图片: 2                      │
│ 10:41:03 无关问题     │ ┌ 概览/时间线 | 查询与候选 | 树导航 | 证据装配 |    │
│  0.4s 零命中          │ │ 提示词与最终请求 | 原始 JSON ┘                    │
│ ...                  │ │                                                  │
│                      │ │  [各 Tab 内容区，可滚动、只读文本框、复制按钮]      │
└──────────────────────┴──────────────────────────────────────────────────┘
```

各 Tab 内容：

1. **概览 / 时间线**
   - 问题原文、最终检索 query、状态（completed/zero_hit/error/cancelled）、总耗时、阶段耗时列表：
     `查询构建 → 候选筛选 → 树导航(逐文档/逐层, 带耗时) → 证据装配 → 提示词注入 → 生成(首字/总耗时)`。
   - 配置快照（存储模式、TopK、候选数、深度、节点数、RecentTurns、ModuleFilter、模型显示名）。
   - Warnings（如 caption 未生成、降级原因、重试次数）。
2. **查询与候选**
   - 原始问题 / 最近追问缓冲 / 最终 query。
   - BM25：tokens 列表、最终 `MATCH` 表达式（说明已加引号/参数化，不是用户原文）、命中文档按名次列表；非 BM25：全量候选文档表格；被排除文档及原因。
   - 候选字段：顺序、DocId（可复制）、标题、版本、模块、摘要。
3. **树导航**
   - 按文档分组，按 depth/attempt 显示卡片：
     - Frontier 节点表格：nodeId、title、sectionPath、summary、locator、isLeaf、charCount。
     - `System Prompt` / `User Prompt` 只读文本区（可复制）。
     - `Raw Response` 只读文本区。
     - 解析结果：DrillDown、AnswerNodes、Reason、忽略的非法 ID、ParseError、是否重试、是否降级、耗时。
4. **证据装配**
   - 最终来源卡片列表（Rank、文档/版本/模块、章节路径、定位符、字符数、Reason、图片 ID/Caption/路径）；每项可展开完整父块原文。
   - 跳过列表及原因（TopK 截断 / 超过 MaxEvidenceChars / 父块缺失 / 父块为空 / 过大）。
   - 汇总：是否 Degraded、总字符数预算使用情况。
5. **提示词与最终请求**
   - 子 Tab：
     - **注入资料预览**：`Instructions`（内置 QA 指令）、`ContextPrompt`、`CitationsPrompt`、每条 `TextSearchResult` 的完整文本（含 `[资料 n]` 头和图片列表）。
     - **最终发送给模型的消息**：`RecordingChatClient` 捕获的真实请求，按消息编号显示 role、AuthorName、来源标注（AIContextProvider/ChatHistory/External）、正文；对上下文注入消息高亮标注“临时注入，不进入会话”。
     - **ChatOptions**：Instructions、Temperature、MaxOutputTokens、Tools（QA 模式应为空）。
     - **模型回复**：原始流式合并文本、reasoning（折叠）、错误/取消、耗时。
6. **原始 JSON**
   - 当前 trace 的完整 JSON（只读），供开发者复制/保存；与导出文件内容一致。

交互细节：

- 列表和详情为快照副本，窗口打开后可点“刷新”获取新 trace；若在窗口打开期间有新 trace 完成，可选自动刷新列表（不强制）。
- 所有长文本使用只读 `TextBox`（`TextWrapping=Wrap` + 垂直滚动）便于复制；搜索关键词可选（二期）。
- Trace 选中后各 Tab 懒加载内容；原始 JSON 按钮生成快照避免频繁序列化。

---

## 8. 实施步骤（建议）

1. **核心 DTO 与 recorder**：`KnowledgeQaDebugModels`、`KnowledgeQaDebugRecorder`；在 `KnowledgeQaEngineOptions`/`KnowledgeQaRuntimeFactory.Map` 接通 Debug 配置。
2. **检索埋点**：`KnowledgeQaRetriever` 候选/证据/查询；`TreeNavigator` 导航 prompt/response/重试/降级。
3. **注入与生成埋点**：`KnowledgeQaRuntime` 记录注入结果；`RecordingChatClient` 包装生成客户端；`AgentFactory` 调试开关分支；`AgentService` trace 生命周期与状态。
4. **配置与存储**：`KnowledgeQaDebugOptions`、`AppSettings`、`appsettings.json`、`SettingsStore`、`SettingsViewModel`。
5. **界面**：`KnowledgeQaDebugStore`、`KnowledgeQaDebugViewModel`、`KnowledgeQaDebugWindow`、设置页开关、主窗口入口、`IDialogService` 打开方法。
6. **测试**：见下节；最后做一次真实模型联调（比对调试窗口中“最终发送消息”与模型实际响应的对应关系）。

---

## 9. 测试与验收

### 9.1 自动化测试（计划）

1. **关闭时零影响**
   - `Debug.Enabled=false`：不创建 wrapper，不产生 trace；现有 53+ 测试全部通过；普通/QA 模式的模型调用次数和消息内容不变。
2. **打开时完整采集（假 `IChatClient`）**
   - 命中问题：
     - `Query.OriginalInput/BuiltQuery` 正确（`RecentTurns=1` 时包含上一轮相关问题）。
     - `Candidates.Documents` 与候选顺序/模块过滤正确；BM25 模式记录 tokens 与命中文档。
     - `Navigations` 包含每层 frontier、system/user prompt、raw response、解析结果；重试/降级有对应记录。
     - `Evidence.Selected` 文本为完整父块、含图片元数据；`Skipped` 记录 TopK/预算截断。
     - `Injection.Results` 与 `Generation.Calls[0].Messages` 中包含 `[资料 n]`、父块、图片 ID/描述；`Instructions` 含 `knowledgeqa-image://<图片ID>` 规则。
     - 最终 `QaSources.DisplaySources` 与事件一致。
   - 零命中：`Status=zero_hit`，`Generation=null`，证据/提示词为空，不调用生成。
   - 网络错误：`Status=error`，`Error` 有原因，`Generation` 记录请求异常；取消：`Status=cancelled`。
   - 树导航词面回退：`UsedLexicalFallback=true`、`Degraded=true`、尝试次数=2。
3. **会话与持久化不受影响**
   - 调试开启问答后 `SessionJson` 仍不含证据原文；`ConversationDocument` 不含调试 trace 字段；trace 不写入 `knowledge/`。
4. **安全**
   - 导出 JSON 中不含 API Key；`ChatOptions` 只包含白名单字段；`DataContent` 无原始字节；导出不写入 `knowledge/`。
5. **内存上限**
   - 连续执行超过 `MaxTracesInMemory` 轮后仅保留最新 N 条；单字段超长被截断且 `Truncated=true`。
6. **配置**
   - 设置保存其他页后 `KnowledgeQa.Debug` 不丢；默认 `Enabled=false`；越界 `MaxTracesInMemory` 校验失败不保存。
7. **UI 冒烟**
   - `KnowledgeQaDebugWindow` 可在 STA 构造；无 trace 时显示空态；选中 trace 后各 Tab 内容可绑定；复制/导出按钮不抛异常。

### 9.2 真实联调验收

- 用已配置的默认模型（如 DeepSeek）运行一轮有命中的问答，打开调试窗口应能：
  1. 在“树导航”看到实际导航 prompt + 模型原始 JSON 回复，且 prompt 中**不含父块正文**（仅目录级摘要/字符数）。
  2. 在“提示词与最终请求”看到实际发送给生成模型的消息中包含 `[资料 1]`、父块原文、可引用图片 ID/描述，以及内置 QA 指令。
  3. 在“证据装配”看到与来源卡片一致的章节/页码/图片元数据。
  4. 在“原始 JSON”导出后重新解析结构合法、无密钥、无图片字节。
- 再执行零命中问题，trace 状态为 `zero_hit`，`Generation` 为空。

---

## 10. 风险与注意事项

1. **提示词捕获必须截获实际调用**：如果只根据现有代码重新拼一份提示词，MAF 的 `ChatClientAgent` 合并 Options、会话历史、`TextSearchProvider` 注入后的结果可能与显示不一致；`RecordingChatClient` 必须透明转发并且只观察，不改变消息/流式更新/取消语义。
2. **流式包装不能缓冲后一次返回**：必须逐条 `yield return`，只旁路累积文本；取消/异常要原样传播，否则破坏现有停止生成体验。
3. **敏感内容**：调试 trace 包含完整父块、图片描述和用户问题；默认只存内存、不自动落盘、不写入 `knowledge/` 或会话；导出需提示。
4. **大对象内存**：父块长度上限 8000 字符、题目/提示词可能数万字符；20 条 trace 通常可接受，但需 `MaxCapturedTextChars`、trace 数和 UI 只读快照保护。
5. **并发**：当前单实例单轮运行假设仍成立；若未来支持并发会话，trace 必须按请求上下文隔离（runtime 实例或 `AsyncLocal`），不能共享全局可变 recorder。
6. **MAF 升级**：`RecordingChatClient` 使用 M.E.AI `IChatClient` 稳定接口，风险低；但 `MessageSource` 标注依赖 `ChatMessageExtensions`（1.29.0），升级时要回归验证。
7. **不改变知识库存储**：调试模式不需要重新导入文档、不重建索引、不改变 `imageId`/caption；与现有知识库完全兼容。
