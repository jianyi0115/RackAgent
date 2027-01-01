# RackAgent 全局调试模式设计稿

> **状态：设计稿，尚未实现。** 本文描述应用级“开发者调试模式”的方案、数据采集边界与界面设计，不代表代码中已存在相关实现。

目标：让开发人员在一个统一的调试入口里看到**每一轮 Agent 运行的完整过程**，包括普通模式与知识库问答模式：

- 用户输入、模型最终收到的消息与选项、流式输出；
- 普通模式下挂载的工具配置、模型发起的工具调用、工具参数、确认结果、工具执行结果与异常；
- 知识库问答模式下的查询构建、BM25/候选文档、树导航提示词与模型回复、证据装配、图片引用、最终注入后的生成请求；
- 零命中拒答、错误、取消、重试、降级等所有分支。

---

## 1. 设计范围

### 1.1 一期范围（在线对话，全模式）

**普通模式（`KnowledgeQa.Enabled=false`）**

1. 本轮输入、状态（completed / error / cancelled）。
2. 运行配置快照：当前模式、默认模型显示名、是否启用知识库、传入模型的温度与最大输出 Token（以及 `ModelCapabilities.Build` 收敛后的实际值）、用户 `SystemPrompt`。
3. 已配置且已挂载的工具集/工具列表（Id、显示名、工具名、描述、是否需要确认、是否包装了确认函数）。
4. 模型调用记录：
   - 每次调用（包含未来工具循环的多轮调用）的最终 `messages`、`ChatOptions`（Instructions、Temperature、MaxOutputTokens、Tools 名称/描述、ResponseFormat 等白名单字段）；
   - 流式回复正文、reasoning 内容（如有）、模型返回的 `FunctionCallContent` / `FunctionResultContent`；
   - 首字耗时、总耗时、错误/取消。
5. 工具调用记录：
   - 工具名、参数（结构化 JSON 或可读摘要）、所属工具集、是否需要确认；
   - 确认弹窗结果（允许/拒绝/未要求确认）、确认耗时；
   - 实际执行耗时、返回值、异常；用户拒绝时的拒绝提示。
6. 最终展示输出（AssistantText 汇总）与错误气泡内容。

**知识库问答模式（`KnowledgeQa.Enabled=true`）**

除上述通用记录外，额外记录一轮 QA 的完整链路：

1. 查询构建：原始输入、最近追问缓冲、`RecentTurns`、最终检索 query。
2. 当前 QA 配置快照：`StorageType`、`TopKChapters`、`MaxCandidateDocs`、`MaxNavigationDepth`、`MaxNodesPerLevel`、`RecentTurns`、`ModuleFilter`。
3. 候选文档：活跃/ready 过滤、`ModuleFilter` 过滤、被排除文档及原因；BM25 模式下记录 query tokens、实际安全 `MATCH` 表达式、命中文档及顺序；非 BM25 时记录全量候选。
4. 树导航逐文档、逐层、逐次尝试：
   - frontier 节点（`nodeId/title/sectionPath/summary/locator/isLeaf/charCount`）；
   - 发送给导航模型的 system/user prompt 原文；
   - 模型原始响应、耗时、是否重试、解析结果（`drillDown/answerNodes/reason`）、被忽略的非法 ID；
   - 词面回退、达到最大深度降级等 `Degraded` 标记及原因。
5. 证据装配：
   - 最终选入来源的完整父块文本、章节路径、定位符、字符数、图片 ID/Caption/路径；
   - 因 `TopKChapters`、`MaxEvidenceChars`、父块缺失/为空/过大而跳过的条目；
   - 总字符数、预算使用情况、是否降级。
6. 提示词注入与最终生成请求：
   - `KnowledgeQaPrompts.Instructions`、`ContextPrompt`、`CitationsPrompt`；
   - `TextSearchProvider` 注入前预览（每条 `TextSearchResult` 的 `SourceName/SourceLink/Text`，含可引用图片列表）；
   - 通过 `RecordingChatClient` 捕获的最终实际请求消息（含证据注入后的 user 消息、会话历史、本轮问题）与 `ChatOptions`；
   - 生成的文本/流式恢复、`QaSources` 事件中的结构化来源；零命中固定拒答时不产生生成调用。

### 1.2 二期扩展

- 入库调试：解析统计、图片过滤/去重、树生成 prompt/response/校验/重试、caption prompt/response；复用同一 `AgentDebugTrace`/Timeline 框架。
- 会话级/应用级运行事件（Agent 重建、设置保存成功/失败、索引重建）可作为独立 `TraceKind=SystemEvent` 记录。

### 1.3 非目标

- 不做远程上报、远程日志、云端会话共享、断点重放/回放。
- 不把调试数据发送给任何模型。
- 不默认落盘，不写入 `knowledge/`、`conversations/`、`settings.json` 或 `AgentSession`。
- 不记录 API Key、Authorization Header、Provider 凭证、图片原始二进制。
- 普通模式与 QA 模式都只在调试开关打开时采集，关闭时零包装、零额外分配。

---

## 2. 关键设计决策

| 编号 | 决策 | 理由 |
|---|---|---|
| D1 | 调试模式是**应用级全局开关**，配置放在 `AppSettings.Debug`，不隶属 `KnowledgeQa` | 普通模式、QA 模式、工具调用都在同一条调试链路里；避免“知识库调试”与“普通调试”两套入口 |
| D2 | 统一 trace 模型 `AgentDebugTrace`，QA 细节作为可选子结构 `KnowledgeQa` | 共用概览、请求、输出、时间线、存储、导出和 UI 框架；普通模式不产生 QA 子结构 |
| D3 | 生成请求用 `RecordingChatClient` 装饰真实 `IChatClient` 捕获 | `ChatClientAgent` 会合并 `ChatOptions`、历史消息、TextSearchProvider 注入；只有截获实际调用才能保证“看到的就是模型收到的” |
| D4 | 工具执行用 `DebuggingAIFunction` + `ConfirmingAIFunction` 观察，不改变工具行为 | 需要看到实际参数、是否确认、返回值和异常；确认弹窗结果也必须可追溯 |
| D5 | 数据只存入有上限的进程内存环形缓冲；手动导出 JSON | 包含问题、文档原文、系统提示词、工具参数/结果，属于敏感数据；不能随发布包或会话文件泄漏 |
| D6 | 不写入 `AgentSession`，证据过滤逻辑不变 | 调试是旁路观察，不能影响模型上下文与历史语义 |
| D7 | 记录白名单字段；不记录密钥/二进制 | 与现有安全约束一致；`DataContent` 只记录 mediaType 与字节长度 |
| D8 | 模型调用记录与工具执行记录分开建模，同时保留模型侧的 FunctionCall/FunctionResult | 模型“请求调用工具”与实际“工具执行/用户确认”是两层信息，排错时都需要 |

---

## 3. 配置设计

### 3.1 `AgentDebugOptions`（新增，`RackAgent/Models/AgentDebugOptions.cs`）

```csharp
public sealed class AgentDebugOptions
{
    public bool Enabled { get; set; } = false;             // 默认关闭
    public int MaxTracesInMemory { get; set; } = 20;       // 1..100，内存保留最近 N 轮
    public int MaxCapturedTextChars { get; set; } = 200000; // 单个文本字段上限，超出截断并标记 truncated
    public bool CaptureReasoning { get; set; } = true;      // 是否记录 reasoning 内容
    public bool CaptureToolArguments { get; set; } = true;  // 是否记录工具完整参数（关闭时只记名称/摘要）
}
```

`AppSettings` 增加顶层属性：

```csharp
public AgentDebugOptions Debug { get; set; } = new();
```

同步修改点：

- `AppSettings.Clone()` 增加 `Debug = Debug.Clone()`。
- `RackAgent/appsettings.json` 的 `RackAgent` 节增加：
  ```json
  "Debug": {
    "Enabled": false,
    "MaxTracesInMemory": 20,
    "MaxCapturedTextChars": 200000,
    "CaptureReasoning": true,
    "CaptureToolArguments": true
  }
  ```
- `SettingsStore.Load()`：旧用户 settings.json 没有 `Debug` 节时继承 appsettings 默认节（沿用 `EnsureKnowledgeQa` 的显式检测思路，不能只依赖属性初始化器）；`Save()` 正常序列化。
- `SettingsViewModel.Load()/SaveAsync()`：保存 `Debug.Clone()`；`Validate` 校验 `MaxTracesInMemory ∈ [1,100]`、`MaxCapturedTextChars >= 1000`；保存前校验失败不落盘、不关窗。
- `KnowledgeQaRuntimeFactory.Map` 等无需携带 Debug；调试由宿主 `AgentService`/`AgentFactory`/`RecordingChatClient` 单独读取 `AppSettings.Debug`。
- 环境变量 `RACKAGENT_DEBUG=1` 可临时强制开启（仅进程内，不写设置；用于开发/自动化测试）。

### 3.2 设置页入口

`SettingsWindow` 新增独立的「调试」Tab（全局，不在知识库 Tab 内）：

- 开关：`开启开发者调试模式`；
- 提示文案：  
  “调试模式会把用户输入、模型请求/回复、系统提示词、工具参数与结果、知识库检索原文与图片描述保存在本进程内存中；仅用于本地开发排查，请勿在涉密环境开启，导出前请确认内容。”
- 只读/可编辑数值：内存 trace 数上限、文本上限；
- 按钮：`打开调试窗口…`；
- 说明：调试数据不写入知识库和会话文件，关闭应用后清空。

---

## 4. 调试数据模型

放在 `RackAgent/Diagnostics/AgentDebugModels.cs`（宿主层，负责普通模式与整体 trace 包装）；知识库细节模型留在 `RackAgent.KnowledgeQa/Diagnostics/KnowledgeQaDebugModels.cs`，通过宿主 trace 引用挂接。

### 4.1 顶层 trace

```csharp
public enum AgentDebugMode { Normal, KnowledgeQa }

public enum AgentDebugTraceStatus
{
    Running,
    Completed,
    ZeroHit,   // 仅 QA 零命中
    Error,
    Cancelled,
}

public sealed class AgentDebugTrace
{
    public string TraceId { get; set; } = Guid.NewGuid().ToString("N");
    public string Kind { get; set; } = "agent-chat"; // agent-chat | ingest | system（二期预留）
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
    public List<ToolInvocationTrace> ToolInvocations { get; set; } = new();
    public List<TraceStep> Steps { get; set; } = new();
    public List<string> Warnings { get; set; } = new();

    // 仅 QA 模式有值
    public KnowledgeQaTrace? KnowledgeQa { get; set; }
}
```

### 4.2 运行配置快照

```csharp
public sealed class AgentConfigSnapshot
{
    public AgentDebugMode Mode { get; set; }
    public string? ModelDisplay { get; set; }        // 如 "默认 · deepseek-flash"，不含 Key
    public bool KnowledgeQaEnabled { get; set; }
    public string? SystemPrompt { get; set; }        // 普通模式生效的 SystemPrompt；QA 模式注明不生效
    public float RequestedTemperature { get; set; }
    public float? EffectiveTemperature { get; set; } // ModelCapabilities.Build 后实际值（推理模型为 null）
    public int RequestedMaxOutputTokens { get; set; }
    public int? EffectiveMaxOutputTokens { get; set; }
    public List<ConfiguredToolSetTrace> ConfiguredToolSets { get; set; } = new();
    public KnowledgeQaConfigTrace? KnowledgeQa { get; set; }
}

public sealed class ConfiguredToolSetTrace
{
    public string Id { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public bool Enabled { get; set; }
    public bool RequireConfirmation { get; set; }
    public string Status { get; set; } = string.Empty; // Loaded / Failed / Empty
    public string? Error { get; set; }
    public List<string> ToolNames { get; set; } = new();
}

public sealed class KnowledgeQaConfigTrace
{
    public string StorageType { get; set; } = "json";
    public int TopKChapters { get; set; }
    public int MaxCandidateDocs { get; set; }
    public int MaxNavigationDepth { get; set; }
    public int MaxNodesPerLevel { get; set; }
    public int RecentTurns { get; set; }
    public string? ModuleFilter { get; set; }
}
```

### 4.3 模型调用记录

```csharp
public sealed class ModelCallTrace
{
    public int Index { get; set; }               // 从 1 开始，支持工具循环多次调用
    public bool Streaming { get; set; }
    public List<DebugMessageTrace> Messages { get; set; } = new();
    public DebugChatOptionsTrace Options { get; set; } = new();

    public string ResponseText { get; set; } = string.Empty;
    public string? ReasoningText { get; set; }
    public List<DebugContentTrace> ResponseContents { get; set; } = new(); // functionCall/functionResult 等

    public DebugUsageTrace? Usage { get; set; }
    public string? Error { get; set; }
    public bool Cancelled { get; set; }
    public long DurationMs { get; set; }
    public long? FirstTokenMs { get; set; }
}

public sealed class DebugMessageTrace
{
    public string Role { get; set; } = string.Empty;
    public string? AuthorName { get; set; }
    public string? MessageSource { get; set; } // AIContextProvider / ChatHistory / External（可取得时）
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
    public string? Kind { get; set; } // AIFunction / ConfirmingAIFunction / DebuggingAIFunction（包装前名称可选）
}

public sealed class DebugUsageTrace
{
    public long? InputTokenCount { get; set; }
    public long? OutputTokenCount { get; set; }
    public long? TotalTokenCount { get; set; }
}
```

### 4.4 工具调用记录

```csharp
public sealed class ToolInvocationTrace
{
    public int Index { get; set; }
    public string? CallId { get; set; }
    public string ToolName { get; set; } = string.Empty;
    public string? ToolSetId { get; set; }
    public string? ArgumentsJson { get; set; }
    public string? ArgumentsSummary { get; set; }

    public bool ConfirmationRequired { get; set; }
    public bool? ConfirmationApproved { get; set; }  // null=未要求确认
    public long? ConfirmationDurationMs { get; set; }

    public string? ResultText { get; set; }
    public string? Error { get; set; }
    public bool Denied { get; set; }                 // 用户拒绝确认，工具未实际执行
    public long DurationMs { get; set; }
}
```

### 4.5 时间线步骤

```csharp
public sealed class TraceStep
{
    public int Index { get; set; }
    public string Phase { get; set; } = string.Empty; // query-build | candidate-select | navigation | evidence | injection | model-call | tool-confirm | tool-invoke | finalize
    public string Name { get; set; } = string.Empty;
    public DateTimeOffset StartedAt { get; set; }
    public long DurationMs { get; set; }
    public string? Detail { get; set; }
}
```

### 4.6 知识库子 trace

知识库项目新增 `RackAgent.KnowledgeQa/Diagnostics/KnowledgeQaDebugModels.cs`，宿主 `AgentDebugTrace.KnowledgeQa` 引用其 `KnowledgeQaTrace`：

```csharp
public sealed class KnowledgeQaTrace
{
    public QueryTrace Query { get; set; } = new();
    public CandidateTrace Candidates { get; set; } = new();
    public List<NavigationTrace> Navigations { get; set; } = new();
    public EvidenceTrace Evidence { get; set; } = new();
    public InjectionTrace Injection { get; set; } = new();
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
    public List<ExcludedDocTrace> ExcludedDocuments { get; set; } = new();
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
    public string? Reason { get; set; }
}

public sealed class ExcludedDocTrace
{
    public string DocId { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Reason { get; set; } = string.Empty; // not_ready | inactive | module_filter | not_found
}

public sealed class NavigationTrace
{
    public string DocId { get; set; } = string.Empty;
    public string DocTitle { get; set; } = string.Empty;
    public int Depth { get; set; }
    public int Attempt { get; set; }
    public List<NavigationFrontierNode> Frontier { get; set; } = new();
    public string SystemPrompt { get; set; } = string.Empty;
    public string UserPrompt { get; set; } = string.Empty;
    public string RawResponse { get; set; } = string.Empty;
    public List<string> DrillDown { get; set; } = new();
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
```

> 宿主模型 `AgentDebugModels.cs` 引用 `KnowledgeQaSource` 与 `KnowledgeQaTrace`，不需要 Core 项目反向引用宿主类型。

---

## 5. 采集架构与埋点

### 5.1 总体流程

```text
MainViewModel.SendAsync
  └─ AgentService.SendAsync(input, progress, ct)
       │
       ├─ 若 Debug.Enabled:
       │    trace = DebugStore.BeginTrace(input, mode, configSnapshot)
       │    AgentDebugContext.Current = new AgentDebugRecorder(trace)   // AsyncLocal
       │
       ├─ 普通模式:
       │    └─ RunStreamingAsync -> RecordingChatClient（包装）
       │         ├─ 记录每次 ModelCallTrace: messages / ChatOptions / updates
       │         ├─ 模型返回 FunctionCallContent -> 工具调用协议记录
       │         ├─ DebuggingAIFunction / ConfirmingAIFunction
       │         │    ├─ 记录 ToolInvocationTrace: 参数/确认/结果/异常/耗时
       │         └─ 流式文本汇总 FinalOutput
       │
       ├─ QA 模式:
       │    ├─ QueryBuilder -> trace.KnowledgeQa.Query
       │    ├─ Retriever -> trace.KnowledgeQa.Candidates / Navigations / Evidence
       │    ├─ GetInjectedResults -> trace.KnowledgeQa.Injection
       │    ├─ 零命中: Status=ZeroHit, FinalOutput=固定拒答, 无 ModelCall
       │    └─ 有命中: RecordingChatClient 捕获最终注入后的生成请求
       │
       └─ finally:
            写入最终 Status/Error/FinalOutput/FinishedAt
            AgentDebugContext.Current = null
            DebugStore.Complete(trace)   // 环形缓冲
```

### 5.2 关键对象

#### 5.2.1 `AgentDebugContext`（宿主 `RackAgent/Services/AgentDebugContext.cs`，新）

```csharp
public static class AgentDebugContext
{
    private static readonly AsyncLocal<AgentDebugRecorder?> CurrentRecorder = new();

    public static AgentDebugRecorder? Current
    {
        get => CurrentRecorder.Value;
        set => CurrentRecorder.Value = value;
    }
}
```

- `AgentService.SendAsync` 在运行开始时设置、结束时清空；`AsyncLocal` 使调用链里的 `RecordingChatClient`、`DebuggingAIFunction`、`ConfirmingAIFunction` 都能拿到当前轮 recorder，而无需把 recorder 沿工具链参数传递。
- 当前 `_isRunning` 保证单轮运行；即使未来支持并发，AsyncLocal 也按执行上下文隔离。
- **Core 项目不引用宿主 `AgentDebugContext`**：`KnowledgeQaRetriever`/`TreeNavigator` 使用 `RackAgent.KnowledgeQa.Diagnostics.KnowledgeQaDebugRecorder?` 可选参数；`AgentService` 在 QA 分支创建它并挂到宿主 recorder 的 `KnowledgeQa` 子 trace。

#### 5.2.2 `AgentDebugRecorder`（宿主，新）

线程安全的单轮记录器，持有 `AgentDebugTrace` 可变对象并暴露：

- `RecordConfig(...)` / `RecordSteps(...)`
- `BeginModelCall(...)` / `RecordModelResponse(...)`
- `RecordToolInvocation(...)` / `RecordConfirmation(...)`（通过 AsyncLocal 当前工具调用作用域关联）
- `AttachKnowledgeQa(KnowledgeQaDebugRecorder qaRecorder)`
- `Finish(status, error, finalOutput)`
- 文本写入时统一经过 `CaptureText(string? text)`：超过 `MaxCapturedTextChars` 截断并置 `trace.Truncated = true`。

#### 5.2.3 `RecordingChatClient`（宿主 `RackAgent/Services/RecordingChatClient.cs`，新）

实现 `IChatClient` 的透明装饰器：

- 非调试模式不创建；调试模式下在 `AgentFactory` 中包装用于创建 Agent 的 `chatClient`（普通模式与 QA 模式相同）。
- `GetResponseAsync` / `GetStreamingResponseAsync`：
  1. 调用前：若 `AgentDebugContext.Current` 存在，创建 `ModelCallTrace` 并快照 `messages` 与白名单 `ChatOptions`；调用 `recorder.BeginModelCall`。
  2. 调用中原样转发每个 `ChatResponseUpdate` / `ChatResponse`，旁路累积文本、reasoning、`FunctionCallContent`、`FunctionResultContent`、`UsageContent`。
  3. 首字/总耗时、异常、`OperationCanceledException` 原样记录并重新抛出。
  4. **绝不能缓冲或改变流式顺序**；如果 `Current` 为空（异常路径/后台调用），直接透传不记录。
- `ChatMessage` 快照：按 `Role/AuthorName/Text/Contents` 转为 `DebugMessageTrace`；`Contents` 按类型映射：
  - `TextContent` → text；
  - `ReasoningContent`（若有）→ reasoning，受 `CaptureReasoning` 控制；
  - `FunctionCallContent` → name/callId/arguments JSON；
  - `FunctionResultContent` → callId/result 文本；
  - `DataContent` → mediaType + data length，不保存字节；
  - 其他 → type + `ToString()` 截断。
- `MessageSource` 用 `GetAgentRequestMessageSourceType()/GetAgentRequestMessageSourceId()` 标注（1.29.0 可用于区分 ChatHistory / AIContextProvider / External）。

#### 5.2.4 `DebuggingAIFunction`（宿主，新）

`DelegatingAIFunction` 包装器，仅调试模式启用：

- 在 `AgentFactory` 挂载普通模式工具时，对每个工具：
  - `inner = set.RequireConfirmation ? new ConfirmingAIFunction(function, _confirmation) : function;`
  - 若调试开启：`tools.Add(new DebuggingAIFunction(inner))`；否则保持现有逻辑。
- `InvokeCoreAsync(arguments, ct)`：
  - 在 `AgentDebugContext.Current` 非空时创建 `ToolInvocationTrace`（工具名、参数 JSON/摘要、开始时间），并设置当前工具调用作用域（`AsyncLocal`）；
  - 调用 `base.InvokeCoreAsync`，捕获返回值/异常、耗时；
  - 最终写回 `ResultText / Error / DurationMs / Denied`。
- `ConfirmingAIFunction.InvokeCoreAsync` 增加调试旁路：确认前后读取 `AgentDebugContext.Current`，记录 `ConfirmationRequired=true`、`ConfirmationApproved`、`ConfirmationDurationMs`；用户拒绝时返回原拒绝文案并标记 `Denied=true`。非调试模式下行为与现在完全一致。
- 工具返回结果按 `MaxCapturedTextChars` 截断；参数由 `CaptureToolArguments` 控制是否记录完整 JSON（关闭时只记录摘要）。
- 模型侧的 `FunctionCallContent` / `FunctionResultContent` 仍由 `AgentService`/`RecordingChatClient` 记录在 `ModelCallTrace.ResponseContents`，不依赖工具执行即可看到模型协议层调用。

#### 5.2.5 `AgentDebugStore`（宿主，新）

- 单例；持有 `AgentDebugOptions` 快照（从当前生效设置更新；环境变量覆盖生效）；内存环形列表 + `lock`。
- `BeginTrace(...)` 创建 trace（运行中可见，可选后续实时刷新）；`Complete(trace)` 更新状态并按 `MaxTracesInMemory` 淘汰最旧 trace。
- `List()` 返回按时间倒序的快照列表；`TryGet(traceId)` 返回深拷贝/不可变快照；`Clear()`；`ExportJson(trace)`。
- 事件 `TraceUpdated`（可选，用于调试窗口打开时自动刷新列表）。
- 不持久化到磁盘；应用退出即丢失。

### 5.3 逐文件埋点清单

| 文件 | 改动 |
|---|---|
| `RackAgent/Models/AgentDebugOptions.cs`（新） | 调试配置 + Validate/Clone |
| `RackAgent/Models/AppSettings.cs` | 增加顶层 `Debug` 属性；`Clone()` 复制 |
| `RackAgent/appsettings.json` | 增加 `RackAgent.Debug` 默认节 |
| `RackAgent/Services/SettingsStore.cs` | 缺少 `Debug` 节时继承默认；归一化/容错 |
| `RackAgent/ViewModels/SettingsViewModel.cs`、`Views/SettingsWindow.xaml` | 新增全局「调试」Tab：开关、上限、打开调试窗口；保存保留并校验 |
| `RackAgent/Diagnostics/AgentDebugModels.cs`（新） | 上述顶层 trace/模型/工具/步骤 DTO |
| `RackAgent/Services/AgentDebugContext.cs`（新） | AsyncLocal recorder 上下文 |
| `RackAgent/Services/AgentDebugRecorder.cs`（新） | 单轮录制、文本截断、模型/工具/步骤写入、Finish |
| `RackAgent/Services/AgentDebugStore.cs`（新） | 内存环形缓冲、读取快照、导出 JSON |
| `RackAgent/Services/RecordingChatClient.cs`（新） | 透明包装 `IChatClient`，捕获最终请求/选项/流式内容/usage/错误 |
| `RackAgent/Services/DebuggingAIFunction.cs`（新） | 包装工具执行，记录参数/结果/异常/耗时 |
| `RackAgent/Services/ConfirmingAIFunction.cs` | 增加调试旁路记录确认结果/耗时（非调试零行为变化） |
| `RackAgent/Services/AgentFactory.cs` | 读取 `settings.Debug.Enabled`：调试开启时包装用于创建 Agent 的 `chatClient` 和每个工具；普通/QA 分支都生效；QA 的 `engine.ChatClient` 导航仍使用原始客户端（由 TreeNavigator 直接记录） |
| `RackAgent/Services/AgentService.cs` | `SendAsync`/`SendKnowledgeQaAsync`：开始/结束 trace；设置当前 context；记录输入、模式、配置快照、Status/Error/FinalOutput；QA 分支创建 `KnowledgeQaDebugRecorder` 并传入检索链路；零命中写 `ZeroHit`；取消/异常保留已完成数据 |
| `RackAgent/Services/KnowledgeQaRuntime.cs` | `GetInjectedResults()` 与 `ToDisplaySource()` 写 `KnowledgeQaTrace.Injection`（预览 + DisplaySources）；支持挂接 `KnowledgeQaDebugRecorder` |
| `RackAgent/Services/KnowledgeQaRuntimeFactory.cs` | 把当前 `AppSettings.Debug.Enabled` 或环境覆盖开关传给 Agent 构建流程（如在 `AgentFactory.CreateAsync` 内直接读取 settings.Debug；无需额外状态） |
| `RackAgent.KnowledgeQa/Diagnostics/KnowledgeQaDebugModels.cs`（新） | QA 子 trace DTO（见 4.6） |
| `RackAgent.KnowledgeQa/Diagnostics/KnowledgeQaDebugRecorder.cs`（新） | QA 单轮记录（Query/Candidates/Navigation/Evidence/Injection），线程安全 + 截断 |
| `RackAgent.KnowledgeQa/Retrieval/KnowledgeQaRetriever.cs` | `RetrieveAsync(string query, CancellationToken ct = default, KnowledgeQaDebugRecorder? debug = null)`（或内部通过 runtime 传入）；记录候选/排除/BM25/证据装配/跳过原因 |
| `RackAgent.KnowledgeQa/Retrieval/TreeNavigator.cs` | `NavigateAsync(..., KnowledgeQaDebugRecorder? debug = null)`；每层每次尝试记录 frontier/system prompt/user prompt/raw response/解析/重试/降级/耗时 |
| `RackAgent/Services/IDialogService.cs`、`Views/DialogService.cs` | 增加 `ShowAgentDebugAsync(string? traceId = null)` 打开 `AgentDebugWindow` |
| `RackAgent/ViewModels/AgentDebugViewModel.cs`（新） | trace 列表、选中 trace、各 Tab 子视图、复制/导出/清空/刷新命令 |
| `RackAgent/Views/AgentDebugWindow.xaml(.cs)`（新） | 全局调试窗口（普通模式/QA 模式动态显示 Tab） |
| `RackAgent/ViewModels/ChatMessageViewModel.cs`、`MainViewModel.cs` | 增加仅内存的 `DebugTraceId`（非持久化），`QaSources`/生成结束/错误时挂到当前助手或错误消息；`MainWindow` 消息下方显示“查看本轮调试”（trace 在内存存在时才显示） |
| `RackAgent/Views/MainWindow.xaml(.cs)` | 标题栏调试入口（调试开启时显示）、消息调试链接/按钮、打开调试窗口 |
| `RackAgent/App.xaml.cs` | 注册 `AgentDebugStore`、`AgentDebugViewModel`、相关 services |

### 5.4 采集时机细节

1. **普通模式开始**：`AgentService.SendAsync` 检查 `_runtime` 后即创建 trace（即使 Agent 未就绪/发送 Error 也可记录输入与错误；若未就绪无模型调用）；从 `_settings` 记录配置快照（SystemPrompt、Temperature、MaxOutputTokens、Effective 值需从 `_runOptions` 读取、工具集/工具列表、模型显示名）。
2. **普通模式模型调用**：`RecordingChatClient` 在 `AgentFactory` 中包装 `chatClient` 后创建 `AsAIAgent(name, instructions, tools)`；流式请求经 MAF 合并 `ChatOptions`（instructions、tools、runOptions 温度/max tokens）后进入 `RecordingChatClient`，因此 `ModelCallTrace.Options` 就是实际值。
3. **工具调用**：MAF 的 `FunctionInvokingChatClient` 在 Agent 内部执行工具时，`DebuggingAIFunction` 记录实际调用；`ConfirmingAIFunction` 记录确认结果；`AgentService.StreamAgentUpdatesAsync` 继续看到 `FunctionCallContent` / `FunctionResultContent` 并写入 `ModelCallTrace.ResponseContents` 与 UI 的 ToolCall/ToolResult 事件；两者共同构成完整工具链路。
4. **QA 模式**：在 `SendKnowledgeQaAsync` 中：
   - 构建 query 前记录 `OriginalInput`/`RecentUserInputs`，构建后记录 `BuiltQuery`；
   - 调用 `Retriever` 时传入 QA recorder，记录候选/导航/证据；
   - `SetEvidence` 后 `GetInjectedResults()` 被 TextSearchProvider 调用时记录 `Injection.Results`；`QaSources` 生成时记录 `Injection.DisplaySources`；
   - 零命中：不设置证据、不调用模型，记录 `Status=ZeroHit`、`FinalOutput=固定拒答`；
   - 有命中：`RecordingChatClient` 捕获的 `ModelCallTrace.Messages` 包含会话历史 + 本轮用户问题 + 注入的参考资料消息；UI 中通过 `MessageSource` 标注哪些是 `AIContextProvider` 注入。
5. **结束**：成功 `Completed`；零命中 `ZeroHit`；检索/模型异常 `Error` 且保留已完成步骤与异常；用户停止/取消 `Cancelled` 且保留已收到的部分流式文本。`FinalOutput` 取本轮所有 `AssistantText` 拼接（QA 零命中为固定拒答文案）。

---

## 6. 安全、隐私与生命周期

1. 默认关闭。开启时设置页与调试窗口顶部显示敏感数据提示；导出前需确认。
2. 不记录 API Key、Authorization Header、Provider 配置中的凭证；模型显示名不含密钥。工具参数/结果可能包含业务数据，仅保存在内存，开发者自行决定是否导出。
3. `ChatOptions` 只记录白名单字段；不整体序列化 `AdditionalProperties`。`DataContent` 只记 `MediaType` 和 `DataLength`，不记录字节。
4. 内存数据受 `MaxTracesInMemory`（默认 20，环形淘汰）和 `MaxCapturedTextChars`（超长截断并置 `Truncated=true`）约束。
5. 不自动写盘，不写入 `knowledge/`、`conversations/`、`settings.json`、SQLite、`AgentSession`；手动“导出 JSON”由开发者选择路径。
6. 调试开关关闭时：不创建 `RecordingChatClient`、不包装工具、不创建 recorder、不分配 trace、不写事件；普通/QA 行为与原实现一致。
7. 调试不改变 `QaHistoryFilters` 过滤结果，`SessionJson` 仍不含知识库证据全文；`KnowledgeQaSource.Images` 等持久化格式不变。
8. 当前 `_isRunning` 单轮模型和 `AsyncLocal` 上下文保证并发安全；若未来支持并发多会话，每个 `SendAsync` 的 AsyncLocal 仍相互隔离，但 `AgentDebugStore` 的 trace 顺序按完成时间记录。

---

## 7. 界面设计

### 7.1 入口

- 设置窗口新增「调试」Tab：`开启开发者调试模式` 开关、敏感数据提示、内存上限、`打开调试窗口…`。
- 主窗口标题栏：调试开启时在状态区显示 `调试` 按钮（普通模式与 QA 模式都显示），点击打开 `AgentDebugWindow`。
- 每轮回答的助手消息（若本轮没有助手气泡，则在错误/提示消息）下方显示临时链接 `查看本轮调试`；`ChatMessageViewModel.DebugTraceId` 只在内存有效，不写入 `PersistedMessage`；重启或重建会话后链接消失。
- 调试窗口可在未进行任何对话时打开，显示空态。

### 7.2 `AgentDebugWindow`

```text
┌ Agent 调试 ──────────────────────────────────────────────────────────────┐
│ [刷新] [复制当前 Trace] [导出 JSON…] [清空] [关闭]                          │
│ 提示：调试数据仅保存在本进程内存，包含问题/提示词/工具参数等敏感信息。         │
├──────────────────────────┬───────────────────────────────────────────────┤
│ Trace 列表（最近 N 条）    │ 详情头部                                      │
│ 10:42:15 普通模式          │ 模式: 普通模式 | 状态: 完成 | 耗时: 1.2s        │
│  完成 1.2s 工具:2          │ 模型调用: 2 | 工具执行: 2 | 错误: 0            │
│ 10:40:31 知识库问答        │ ┌ 概览/时间线 | 请求与回复 | 工具调用 |          │
│  命中 3.2s 导航:2 来源:1   │ │ 原始 JSON ┐  (+ QA 模式: 查询与候选 |         │
│ 10:39:02 普通模式          │ │            │   树导航 | 证据装配 |            │
│  错误 0.1s                 │ │            │   提示词注入)                    │
└──────────────────────────┴───────────────────────────────────────────────┘
```

Tab 设计（普通模式与 QA 模式共用，QA 额外显示 QA Tab）：

1. **概览 / 时间线**
   - 输入、最终输出摘要、状态、模式、模型显示名、总耗时；
   - 配置快照：SystemPrompt、Temperature 请求值/实际值、MaxOutputTokens、启用的工具集与工具、QA 配置（若启用）；
   - 时间线步骤列表：阶段、名称、耗时、详情（查询构建/候选/导航/证据装配/模型调用/工具确认/工具执行/最终输出），错误/取消/零命中标记。
2. **请求与最终回复（所有模式）**
   - 模型调用列表（支持工具循环多轮调用），每轮展开：
     - 最终发送的 messages：role、AuthorName、来源标注（AIChatProvider/ChatHistory/External）、正文；QA 注入消息高亮标注“临时注入，不进入会话”；
     - ChatOptions：Instructions、Temperature、MaxOutputTokens、Tools 列表名称/描述、ResponseFormat；
     - 回复：正文（流式合并）、reasoning（折叠）、`FunctionCall`/`FunctionResult` 内容、usage（如提供）、错误/取消、首字/总耗时。
   - QA 模式额外有「提示词注入」信息（可合并在 QA 专属 Tab，见下）。
3. **工具调用（所有模式）**
   - 顶部：本轮挂载工具列表/工具集（名称、描述、是否需确认）；QA 模式显示“未挂载通用工具”。
   - 表格/卡片：序号、工具名、所属工具集、参数、是否需要确认、确认结果（允许/拒绝/未要求）、确认耗时、执行结果、异常、耗时。
   - 与模型侧 FunctionCall 对应关系：显示 CallId（如可获得）或按顺序对应；用户拒绝时红色标记 `已拒绝，未执行`。
   - 无工具调用时显示空态说明。
4. **知识库专属 Tab（仅 `Mode=KnowledgeQa` 且存在 QA trace 时显示）**
   - **查询与候选**：原始输入/最近追问/最终 query；BM25 tokens、`MATCH` 表达式、命中文档顺序；非 BM25 全量候选；被排除文档及原因。
   - **树导航**：按文档、深度、尝试次数展示 frontier 表、system/user prompt、raw response、解析结果、非法 ID、parse error、重试/降级标记、耗时。
   - **证据装配**：选入来源（Rank、文档、版本、章节、定位、字符数、图片 ID/Caption、Reason，展开可见完整父块文本）；跳过列表及原因；预算总计、Degraded 标记。
   - **提示词与注入**：`Instructions`、`ContextPrompt`、`CitationsPrompt`、每条 `TextSearchResult` 预览、`DisplaySources`（=QaSources 事件内容），以及图片 Markdown 引用说明。
5. **原始 JSON**
   - 当前 trace 完整 JSON（只读、可复制、可导出）；导出前提示敏感信息；`DataContent` 无字节、无密钥。
6. **trace 列表**
   - 显示时间、模式（普通/知识库）、问题摘要、状态、耗时、工具调用数（普通模式）/导航调用数/来源数（QA 模式）。
   - 支持按模式筛选（可选二期）；窗口打开期间新 trace 可手动刷新，或监听 `DebugStore.TraceUpdated` 刷新列表（详情不强制实时刷新，避免流式高频重绘）。

界面交互：

- 选择列表项后加载快照；长文本用只读 `TextBox`（自动换行/滚动）方便复制；各长 section 可折叠。
- 一键复制当前 tab 文本；导出 JSON 使用 `SaveFileDialog`，默认文件名 `rackagent-debug-{time}-{traceId}.json`。
- “清空”仅清内存 trace，需确认。

---

## 8. 测试与验收（计划）

### 8.1 自动化测试

1. **关闭调试时零回归**
   - `Debug.Enabled=false`：普通模式工具挂载/调用、QA 模式证据注入与历史过滤、现有全部测试不变；不调用 `RecordingChatClient`/`DebuggingAIFunction`；`AgentDebugStore` 为空。
2. **普通模式采集**
   - 用假 `IChatClient` 返回文本：trace `Mode=Normal`、`Input`、`Config`（SystemPrompt、temperature/max tokens、工具集配置）、`ModelCalls[0].Messages`（含 system/instructions、会话历史、用户输入）、`Options`、`ResponseText`、`FinalOutput`、状态与耗时。
   - 工具调用（需确认与不需确认各一个）：假模型先输出 `FunctionCallContent`，工具实际执行后输出最终回答；断言 trace 中有对应 `ToolInvocations`（工具名、参数、确认结果、结果、耗时）及多轮 `ModelCalls`；确认弹窗返回拒绝时工具不执行、`Denied=true`、返回拒绝文案；工具抛异常时记录 `Error` 且错误仍正常回传给模型/UI。
   - 工具配置快照：启用/禁用/失败工具集状态正确；QA 模式挂载工具列表为空。
   - 取消/模型异常：状态 `Cancelled/Error`，保留已收到的部分文本与异常信息，不产生未完成等待。
3. **QA 模式采集**
   - 命中问题：`KnowledgeQa.Query/Candidates/Navigations/Evidence/Injection` 完整；导航 prompt 只含目录级信息不含父块正文；最终 `ModelCalls[0].Messages` 包含 `[资料 1]`、父块、图片 ID/Caption；`Injection.DisplaySources` 与 `QaSources` 事件一致。
   - 零命中：`Status=ZeroHit`，`KnowledgeQa` 记录候选/空选择，`ModelCalls` 为空（无生成调用），`FinalOutput` 为固定拒答；`SessionJson` 未变化。
   - 导航重试/词面回退/最大深度降级：`Navigations` 有 Attempt=2/`UsedLexicalFallback`/`Degraded` 对应记录。
   - 证据预算裁剪/跳过：`Skipped` 记录 topk/budget 等原因。
4. **安全与存储**
   - trace JSON 不含 API Key；`DataContent` 无字节；`ChatOptions` 无 `AdditionalProperties`；调试开启问答后 `SessionJson` 仍不含证据原文；`knowledge/` 与 `conversations/` 不出现 trace 内容；应用重启后内存 trace 为空。
5. **配置兼容**
   - 旧 settings.json 无 `Debug` → 继承 appsettings 默认 `Enabled=false`；`SettingsViewModel.SaveAsync` 只改模型/工具时保留 `Debug`；`MaxTracesInMemory` 越界校验失败不保存/不关窗。
   - `AppSettings.Clone()` 深拷贝 `Debug`。
6. **日志上限**
   - 连续超过 `MaxTracesInMemory` 轮仅保留最新 N 条；单字段超出 `MaxCapturedTextChars` 截断且 `Truncated=true`。
7. **UI 冒烟**
   - `AgentDebugWindow` 可在 STA 构造；无 trace 空态、普通模式 trace（无 QA Tab）、QA trace（有 QA Tab）、工具调用展示/复制/导出不抛异常；主窗口入口/消息调试链接在关闭调试时不显示；设置页「调试」Tab 构造正常。

### 8.2 真实模型联调验收

- 配置 DeepSeek 等真实模型：
  1. 普通模式问一个会触发时间/数学工具的问题（临时开启工具确认/允许）：调试窗口能看到系统提示词、模型请求、模型输出的 FunctionCall、工具参数/结果、第二次模型调用的最终回答，以及确认弹窗结果。
  2. 知识库问答模式问一个有命中的问题：调试窗口看到查询构建、BM25/候选、每层导航 prompt/原始回复、证据装配、最终注入后的生成请求（含 `[资料 n]` 与可引用图片列表）、模型回复与 `QaSources`。
  3. 零命中问题：`Status=ZeroHit`，无生成模型调用，固定拒答。
  4. 导出一份 trace JSON，确认结构可解析、无 Key、无图片字节。

---

## 9. 实施顺序（建议）

1. `AgentDebugOptions` + 设置页/`AppSettings`/`SettingsStore` 接线与测试。
2. 宿主 DTO/Recorder/Store/Context；`AgentService` 输入/输出/状态/配置快照/零命中与错误采集。
3. `RecordingChatClient` + `AgentFactory` 包装（普通 + QA）+ 普通模式模型调用采集。
4. `DebuggingAIFunction` + `ConfirmingAIFunction` 旁路 + 工具调用/确认/结果采集与测试。
5. 知识库子 trace 模型 + `KnowledgeQaRetriever`/`TreeNavigator`/`KnowledgeQaRuntime` 埋点（复用现有 QA 流程测试）。
6. `AgentDebugViewModel` + `AgentDebugWindow` + 设置/主窗口/消息入口 + UI 冒烟测试。
7. 真实模型联调（普通模式工具调用 + QA 图文流程）+ Release 构建验证。

---

## 10. 风险与注意事项

1. **全局包装不能改变行为**：`RecordingChatClient` 必须逐条转发流式更新，不能缓冲/丢弃 reasoning/function 内容；`DebuggingAIFunction`/`ConfirmingAIFunction` 必须保留原异常语义与拒绝文案；调试关闭时完全不进入包装路径。
2. **工具参数与结果敏感**：普通模式工具可能读写文件或访问外部系统，参数/结果进入内存 trace；必须保留开关提示、默认只存内存、手动导出确认。
3. **确认弹窗线程**：`ConfirmingAIFunction` 确认回调发生在工具执行线程/UI 调度；调试记录只做旁路写内存，不能阻塞或改变确认结果。
4. **AsyncLocal 生命周期**：`AgentService.SendAsync` 必须在 `finally` 中清空 `AgentDebugContext.Current`；嵌套调用（QA 导航直接调用 IChatClient）不经过生成 wrapper，避免把导航调用误记入 `ModelCalls`。
5. **模型工具循环多调用**：`ModelCalls` 按 Index 追加；`ToolInvocations` 独立按执行顺序追加；UI 不能假设只有一次模型调用。
6. **MAF 升级**：`RecordingChatClient` 基于 `IChatClient` 稳定接口；`FunctionCallContent/FunctionResultContent/UsageContent` 与 `ChatMessageExtensions` 在升级 MAF/M.E.AI 后需回归；`ConfirmingAIFunction` 使用 `DelegatingAIFunction`，同样回归。
7. **性能**：调试开启时保留 JSON 序列化快照/流式累积会增加内存与 CPU，但默认关闭；限制 trace 数与文本长度，导出时序列化快照避免 UI 卡顿。
8. **QA 与普通模式共享数据模型但不强耦合**：Core 的 `KnowledgeQaTrace` 只通过宿主 `AgentDebugTrace.KnowledgeQa?` 引用；普通模式不加载/创建任何知识库 trace 结构。
