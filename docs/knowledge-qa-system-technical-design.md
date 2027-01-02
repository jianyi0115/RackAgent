# 文档知识库问答系统技术方案（RackAgent 集成版）

> **状态：已实现。** 本文描述的通用「知识库问答」能力已在当前 RackAgent 代码中实现并集成，并通过自动化测试与 Release 构建验证；实现状态更新日期 2027-01-02。
>
> **基线：** `page-index` 分支（`9bbf3d0`，与 `main` 相同）的 RackAgent 代码，设计核对日期 2027-01-01。技术栈以 `RackAgent/RackAgent.csproj` 为准：`net10.0-windows`、WPF、Microsoft.Agents.AI 1.29.0、Microsoft.Extensions.AI.OpenAI 11.1.0。
>
> **约定：** 下文“现有 / 当前”指基线代码的真实行为；“新增 / 改为”是设计目标；这些设计目标均已按本文落地，测试与验收结果见实现状态说明。
>
> **实现状态（2027-01-02）：**
> - 已实现：配置与设置界面（含存储类型、知识库读取模型、通用/读取模型思考开关）、JSON/SQLite/FTS5 三层存储与重建、DOCX/PDF 解析与扫描件检测、图片抽取与可选 caption、PageIndex 风格树生成与校验、父/子切块与超长叶子拆分、树导航与 BM25 文档初筛、零命中确定性拒答、`TextSearchProvider` 注入与过滤式会话历史、来源事件与来源卡片、Markdown 内嵌图片按图片 ID 渲染、底部文档引用单击打开原文档、文档启用/禁用及重建索引排除禁用文档、文档导入/删除/重组索引与校验、存储类型切换和 SQLite/BM25 降级清理。
> - 可选增强项说明：`RenderPageImages`（Docnet.Core 逐页渲染）作为默认关闭的可选能力，配置字段已保留；当前版本配置为 `true` 时会跳过页面渲染并记录警告，不影响文本解析、嵌入图片抽取与问答主链路。其余设计内容已实现。
> - 后续增量：按图片 ID 的 Markdown 图文混合输出、独立知识库读取模型与思考开关、并行文档导航/缓存优化、检索与生成状态分离、Agent 调试模式等，均已在此设计基础上补充实现。
> - **待实现增量（2027-01-02 设计）：** §9.8 新增「知识库应用模式」三种 Strategy 实现：`fixed_pipeline`（当前已实现的固定流水线）、`conversational`（多轮对话编排）、`tool_calling`（通用工具调用，知识库查询作为一个只读工具）。当前代码仅实现 `fixed_pipeline`；`ApplicationMode` 配置、其余两种模式及本文相关增量条目均为待实现设计，不改变上述已实现基线。

---

## 1. 当前代码基线与约束

### 1.1 代码锚点

| 主题 | 位置 | 关键事实（对设计的影响） |
|---|---|---|
| 项目/依赖 | [`RackAgent.csproj`](../RackAgent/RackAgent.csproj) | `net10.0-windows`、`UseWPF`、`WinExe`；MAF 1.29.0、M.E.AI.OpenAI 11.1.0、Markdig 1.6.0、Hosting 10.0.16；无 SQLite / PDF / OpenXML 依赖 |
| 组合根 | [`App.xaml.cs`](../RackAgent/App.xaml.cs) | Generic Host DI；单实例互斥体 `RackAgent.SingleInstance`；启动顺序为 设置→工具集加载→`ApplySettingsAsync`→`MainViewModel.InitializeAsync`。新服务在此注册。 |
| Agent 装配 | [`AgentFactory.cs`](../RackAgent/Services/AgentFactory.cs) | 解析全局唯一默认模型 → `IChatClientFactory.CreateAsync` → `chatClient.AsAIAgent(name, instructions, tools)`。当前没有任何 `AIContextProvider`；工具按启用集合整体挂载。 |
| Agent 运行 | [`AgentService.cs`](../RackAgent/Services/AgentService.cs) | 持有单个 `_agent` / `_session`；`ApplySettingsAsync` 先导出旧会话、重建 Agent、再尝试恢复；`SendAsync` 用 `RunStreamingAsync(input, _session, runOptions, ct)`；运行参数由 `ModelCapabilities.Build` 生成。 |
| 模型接入 | [`IChatClientFactory.cs`](../RackAgent/Services/IChatClientFactory.cs)、[`OpenAiProtocolChatClientFactory.cs`](../RackAgent/Services/OpenAiProtocolChatClientFactory.cs) | 两个 Kind：`openai-compatible` 与 `openai-responses`。当前工厂**要求非空 API Key**（本地 Ollama 也需要填一个占位 Key）；通过 OpenAI SDK 的 Endpoint 构造。 |
| 模型能力 | [`ModelCapabilities.cs`](../RackAgent/Services/ModelCapabilities.cs) | 推理/新一代模型自动去掉 `temperature`；模型级 `MaxOutputTokens` 可覆盖全局；未知模型名按非推理模型处理。 |
| 设置 | [`AppSettings.cs`](../RackAgent/Models/AppSettings.cs)、[`SettingsStore.cs`](../RackAgent/Services/SettingsStore.cs)、[`SettingsViewModel.cs`](../RackAgent/ViewModels/SettingsViewModel.cs) | 默认值来自 `appsettings.json` 的 `RackAgent` 节；用户覆盖写 `%AppData%\RackAgent\settings.json`。**`SettingsViewModel.SaveAsync` 每次 `new AppSettings` 重建对象（285–304 行）**，新增配置节必须显式带入，否则保存其他页会丢失它。`AppSettings.Clone()` 也要同步。 |
| 工具集 | [`IToolProvider.cs`](../RackAgent.Abstractions/IToolProvider.cs)、[`ToolSetLoader.cs`](../RackAgent/Services/ToolSetLoader.cs) | 一个程序集 = 一个工具集；扫描公开、非抽象、有无参构造的 `IToolProvider`。工具集插件拿不到 DI 服务，也不适合“每轮必查”。因此知识库问答不做成工具集。 |
| 数据根 | [`AppDataPaths.cs`](../RackAgent/Services/AppDataPaths.cs)、[`ToolSetLoader.cs`](../RackAgent/Services/ToolSetLoader.cs) | `AppDataPaths.Root` 继续承载设置、会话、凭证（`RackAGENT_DATA_DIR` 可覆盖）；**知识库数据不复用它**，固定放到 `AppContext.BaseDirectory\knowledge`（exe 所在目录，见 §5.2）。`ToolSetLoader` 已经用 `AppContext.BaseDirectory` 定位外部程序集，exe 目录作为可随包发布的位置有先例。 |
| 会话 | [`ConversationStore.cs`](../RackAgent/Services/ConversationStore.cs)、[`ConversationDocument.cs`](../RackAgent/Models/ConversationDocument.cs)、[`ConversationSnapshot.cs`](../RackAgent/Models/ConversationSnapshot.cs) | 会话存 `conversations/index.json` + `conversations/<id>.json`；JSON 用 camelCase + indented，原子替换；`PersistedMessage` 目前只有 `Role / Text / Timestamp`。 |
| 消息流 | [`AgentStreamEvent.cs`](../RackAgent/Models/AgentStreamEvent.cs)、[`ChatMessageViewModel.cs`](../RackAgent/ViewModels/ChatMessageViewModel.cs)、[`MainViewModel.cs`](../RackAgent/ViewModels/MainViewModel.cs) | 事件种类：AssistantText / ToolCall / ToolResult / Error / Status（Status 目前 UI 未处理）；`MainViewModel.SendAsync` 只在收到 AssistantText 时创建助手气泡；会话落盘在 finally 中调用 `SaveCurrentConversationAsync`。 |
| 界面 | [`MainWindow.xaml`](../RackAgent/Views/MainWindow.xaml)、[`SettingsWindow.xaml`](../RackAgent/Views/SettingsWindow.xaml) | 左侧 240px 可折叠会话栏 + 标题栏按钮；设置窗口是「通用 / 模型 / 工具」三个 TabItem，保存后统一 `ApplySettingsAsync` 重建 Agent。 |

### 1.2 对设计的硬约束

1. **只能进程内完成。** 没有 Controller/Web 前端，入库和问答都得作为 WPF 宿主的后台任务运行；长任务不能阻塞 UI 线程，需要 `CancellationToken` 和 `IProgress<T>`。
2. **不复制模型配置。** 导航、生成都使用 RackAgent 当前默认模型；本地化部署就是把该提供商指向本地 OpenAI 兼容服务，不再单独维护 Ollama 配置。
3. **让设置保存闭环。** 新增的 `KnowledgeQa` 配置必须同时改 `AppSettings`、`AppSettings.Clone()`、`SettingsStore.Load/Save`、`SettingsViewModel.Load/SaveAsync`，否则会被下一次保存抹掉。
4. **回答路径兼容现有流式 UI。** 新的来源信息必须沿 `AgentStreamEvent → ChatMessageViewModel → PersistedMessage → ReplaceMessages` 全链路补齐；旧会话文件没有该字段时必须照常打开。
5. **不破坏普通模式。** `KnowledgeQa.Enabled=false`（默认）时，Agent 构建、工具挂载、系统提示词、会话保存都与现在一致；所有新增 UI 入口可以不打扰现有聊天。
6. **知识库数据放 exe 目录。** 知识库根 = `Path.Combine(AppContext.BaseDirectory, "knowledge")`；预处理完成后的知识库目录可以和 exe 一起发布。**不写 `AppDataPaths.Root`，也不写当前工作目录**；测试/隔离用 `RackAGENT_KNOWLEDGE_DIR` 指向临时目录覆盖。exe 目录的写权限是导入、删除、重建与 SQLite 运行的前提（见 §5.2、§13）。
7. **API 以仓库锁定版本的实测为准。** MAF 升级（当前 1.29.0）时需要重新验证 `TextSearchProvider`、`ChatClientAgentOptions`、结果类型和会话状态行为。

---

## 2. 目标与非目标

### 2.1 建设目标

在 RackAgent 内新增一个默认关闭、打开后全应用进入的「知识库问答模式」，提供：

1. **私有化、本地化优先**：导入的文档、图片、树/块索引、导航与生成链路都在本机完成；只有显式配置的 VLM caption 或用户选择的云端默认模型才出网。检索/存储逻辑不依赖 Python。
2. **术语、菜单名、错误码、参数名类查询有稳定召回**；操作步骤类问题返回**完整章节原文**，不跨块截断步骤。
3. **证据约束**：生成只依据本轮注入的父块；无检索结果直接固定拒答；有结果但不足时按内置指令明确说明缺少依据；正文带 `[n]`，界面给出对应来源卡片、章节路径、PDF 页码（Word 为段落定位）和关联截图。
4. **三层存储可渐进启用**：JSON 可读可审计；SQLite 提供事务化派生索引；BM25 作为默认关闭的文档级初筛插件。
5. **可管控的入库**：`.docx` 与文本层 PDF；扫描件/缺文本层立即终止并给出页码；失败文档不进入检索；可删除、可重建索引；同一文档组只保留一个活动版本。
6. **改动自洽**：设置保存不丢配置；旧会话不坏；QA 开关切换后消息历史保留；普通模式不回归。
7. **许可合规**：只用宽松许可的 .NET 组件与 SQLite/FTS5，不含 AGPL 组件与 Python 运行时。

### 2.2 本期不做（非目标）

- 不新增 ASP.NET Core / Kestrel 服务端、不提供 HTTP API、不做多用户并发共享服务。
- 不做 OCR（含扫描件、纯图片表格）；不做 `.doc` / `.rtf` / `.txt` / Markdown 导入；只支持 `.docx` 与 PDF。
- 不做 Embedding / 向量检索 / reranker / Milvus；只保留 §12.4 的远期评估触发条件。
- 不做按会话切换「普通 / 知识库」模式：一期是**应用级全局开关**；打开后所有会话都按知识库问答规则运行。
- 不做会话级模型、导航模型与生成模型分离：两者共用全局默认模型。仅 caption 可选指定另一个已配置的模型。
- 模式一 `fixed_pipeline` 与模式二 `conversational` 不在 QA 模式使用通用工具，也不让模型自行决定调用检索；模式三 `tool_calling` 是显式选择的通用工具调用模式：挂载已启用的通用工具，并把知识库查询作为一个只读 `AITool` 提供给模型（见 §9.8），但不把知识库做成 `IToolProvider` 工具集。
- 不做表格结构还原、公式排版、图片 OCR、界面控件定位等深度文档理解。
- 不做版本自动比较/合并、旧版自动回滚；不做云端同步；不做跨设备同步。
- 不承诺 Word 的页码；不把 `temperature=0.1` 当作所有模型的固定值（采样参数按 `ModelCapabilities` 收敛）。

### 2.3 关键设计决策

| 编号 | 决策 | 理由 |
|---|---|---|
| D1 | 知识库问答是 host 内置模式，不是 `IToolProvider` 工具集 | 知识库检索/导航需要 DI、存储与确定性编排，不适合作为外部工具集插件；模式三通过内部只读 `AITool` 暴露查询，也不实现 `IToolProvider`。 |
| D2 | 模式一/二先预检、再交给 `TextSearchProvider` 注入；模式三由模型调用知识库工具 | 预检能把“无命中”变成不调用生成的确定性拒答，并拿到结构化来源供 UI 持久化；模式三按通用 Agent 的工具循环处理，证据由本轮 `EvidenceLedger` 收集；模式一/二仍需过滤式 `ChatHistoryProvider`（§9.5），否则注入消息会被写进会话并累积。 |
| D3 | 全局默认模型同时做导航与生成，共享同一次构造的 `IChatClient` | 契合 RackAgent「全局唯一默认模型」；`AgentFactory` 已解析好提供商与凭证，直接复用，不写第二套密钥/端点。 |
| D4 | JSON 是事实来源，SQLite / FTS 是派生索引 | WPF 单进程、单实例；避免两处事实不一致带来的修复负担；可随时重建，切层安全。 |
| D5 | 模式一/二不挂载通用工具、不使用用户 `SystemPrompt`；模式三按通用工具调用模式挂载工具与用户提示词 | 模式一/二保证“只基于知识库证据”的约束不被文件读取等工具或自定义提示词绕过；模式三是显式选择的通用 Agent 模式，允许通用工具参与，但通过工具指引和来源账本尽量引导使用知识库；普通模式下两者照旧。 |
| D6 | 引用作为结构化数据保存（元数据），不从模型答案反解析 | 模型可能漏标 `[n]`；真实检索来源需要独立记录才能可靠显示截图与追溯。 |
| D7 | 层级用一个 `StorageType` 表达，不再保留多布尔开关 | 多个布尔/枚举开关可能互相矛盾；单值让非法组合不存在，非法值显式报错。 |
| D8 | 文档定位符区分 PDF 页码与 Word 段落 | Word 的 OpenXML 没有可靠分页信息；假装有页码会误导引用。 |
| D9 | 启用知识库后通过 `ApplicationMode` 选择三种应用模式，每种模式是一个 Strategy 实现 | 固定流水线、多轮编排和通用工具调用在 Agent 构造、工具挂载、检索触发、历史处理上差异很大；用策略隔离，避免 if/else 散落，也便于逐步演进和回归旧行为。 |
| D10 | 三种模式共享存储、检索、证据格式、来源模型与公共运行时，模式只决定“如何编排一轮对话” | 避免复制解析/树导航/BM25/SQLite/图片/来源实现；共享基础设施统一修复（如只允许叶子证据、预算分配）。 |
| D11 | 模式三把知识库查询封装为一个只读 `AITool`，由模型自主决定调用次数（有上限） | 满足通用工具调用场景，同时仍复用本地知识库的检索与来源能力；模式三不承诺“只基于证据拒答”，需在产品/UI 上明确其语义弱于模式一/二。 |

---

## 3. 总体架构

### 3.1 进程内组件图

```text
RackAgent.exe (WPF, 单进程, 单实例)
│
├─ 现有壳层
│   App.xaml.cs DI ── MainWindow / SettingsWindow / MainViewModel
│        │
│        ├─ SettingsStore / AppDataPaths / ConversationStore
│        ├─ ToolSetLoader / ToolSetRegistry / ConfirmingAIFunction
│        └─ AgentService ── AgentFactory ── IChatClientFactory ── OpenAI 兼容 / Responses
│                              │
│                              └─ tools（普通模式）；QA 模式下不挂载
│
├─ 新增：RackAgent.KnowledgeQa 类库（net10.0，被宿主引用；不是工具集）
│   ├─ Ingestion  导入作业、解析、扫描件检测、图片抽取、caption、树生成、切块
│   ├─ Storage    JSON 基础层 / SQLite 层 / FTS5 层、仓储、重建索引
│   └─ Retrieval  BM25 文档初筛、TreeNavigator、证据装配、Prompt
│
└─ 新增：宿主集成点
    ├─ KnowledgeQaRuntime（每套 Agent 运行时创建，绑定同一个 IChatClient）
    ├─ TextSearchProvider（Microsoft.Agents.AI 1.29.0，BeforeAIInvoke）
    ├─ KnowledgeLibraryWindow / SettingsWindow 新 Tab / MainWindow 来源卡片
    └─ AgentStreamEvent.QaSources + PersistedMessage.Sources
```

数据流经 `<exe 所在目录>\knowledge\` 落盘（`AppContext.BaseDirectory\knowledge`，见 §5.2）。模型调用**全部**走宿主的 `IChatClientFactory`：默认模型用于树生成（入库时）、树导航、答案生成；可选的 `CaptionModel` 也必须是已配置的提供商/模型。没有第二个 HTTP 客户端、没有独立后端。

### 3.2 离线入库

```text
用户选择 .docx / .pdf + 填写标题/模块/版本
  → 预检：格式白名单、文件可读、模型已配置、docKey 冲突确认
  → 复制源文件到 library/sources/{docId}/，计算 SHA-256
  → 解析（OpenXML / PdfPig）→ 扫描件检测（无文本层立即抛错）
  → 图片抽取、过滤（<80px）、落盘
  → ┐ 树生成（LLM，结构化 JSON，按页/段落锚点）
      ├ 可并行；必须先于切块完成
      └ 图片 caption（可选 VLM；失败仅警告）
  → 合并 caption 到对应段落/节点原文 → 按树节点切父块 + 子块
  → 写 JSON 基础层 → [StorageType 包含 sqlite] 单事务写 SQLite → [sqlite_bm25] 回填 docs_fts
  → catalog 状态 ready，参与后续检索
```

### 3.3 在线问答

```text
用户提问（MainViewModel.SendAsync）
  → AgentService.SendAsync（QA 模式且 KnowledgeQaRuntime 存在）
  → KnowledgeQaRuntime.RetrieveAsync(query)
        ├─ [sqlite_bm25] docs_fts 文档级初筛（top N，默认 3）
        ├─ 非 BM25：catalog 中 ready + active 的候选（必要时先做一次文档路由）
        ├─ TreeNavigator（复用 AgentFactory 的 IChatClient）逐层选择节点
        └─ 提取父块原文 + 图片列表 → QaSource[]
  → 0 条：直接输出固定拒答文案（不调用生成模型，不调用工具）
  → >0 条：把结果放入本轮缓存
  → Agent.RunStreamingAsync
        └─ TextSearchProvider（BeforeAIInvoke）读取本轮缓存，临时注入“资料 [n]”
     （配合过滤式 ChatHistoryProvider，注入消息不写入会话状态；见 §9.5）
  → 流式答案（模型只看到内置 QA 指令 + 本轮资料 + 会话历史）
  → 结束后发 QaSources 事件 → MainViewModel 挂到助手消息 → 会话落盘
  → 用户看到答案正文 + 来源卡片 + 截图缩略图；下次提问重新检索
```

### 3.4 普通模式与知识库应用模式

普通模式（`KnowledgeQa.Enabled=false`）保持既有行为；`Enabled=true` 时再按 `KnowledgeQa.ApplicationMode` 选择三种知识库应用模式之一（§9.8）。

| 项目 | 普通模式（默认，`KnowledgeQa.Enabled=false`） | 知识库应用模式（`Enabled=true`，按 `ApplicationMode`） |
|---|---|---|
| Agent instructions | `AppSettings.SystemPrompt` | `fixed_pipeline` / `conversational`：内置 QA 指令；`tool_calling`：用户 `SystemPrompt` + 固定知识库工具使用指引 |
| 工具 | 按已启用的 `ToolSetRegistry` 挂载，含确认包装 | `fixed_pipeline` / `conversational`：不挂载通用工具；`tool_calling`：挂载已启用通用工具 + 只读知识库查询工具 |
| 上下文提供者 | 无 | `fixed_pipeline` / `conversational`：过滤式 `TextSearchProvider`；`tool_calling`：无 `TextSearchProvider`，走通用工具循环 |
| 检索 | 不执行 | `fixed_pipeline`：单次预检、零命中固定拒答；`conversational`：查询理解 + 一次/有界补充检索；`tool_calling`：由模型按需调用知识库工具，可多次（有上限） |
| 采样参数 | `ModelCapabilities.Build(Temperature, MaxOutputTokens)` | 同上（不硬编码 temperature） |
| 会话历史 | 正常 | `fixed_pipeline`：沿用 §9.4/§9.5 语义；`conversational`：普通轮次（含零命中/澄清）全部进入模型历史，证据全文过滤；`tool_calling`：正常 Agent 工具/会话历史，知识库工具结果持久化前脱敏为来源引用 |
| 数据访问 | 不访问 knowledge 目录 | 读知识库；按模式触发检索或工具调用 |

模式是**应用级**的：保存设置后 `AgentService.ApplySettingsAsync` 重建 Agent。工具集的启用状态仍保存在设置里，`fixed_pipeline` / `conversational` 下不挂载，切回 `tool_calling` 或普通模式时按规则恢复。

| 知识库应用模式 | 模式 ID | 定位 | 是否默认 |
|---|---|---|---|
| 固定流水线（当前实现） | `fixed_pipeline` | 现有单次预检 → 证据注入 → 生成，确定性零命中拒答 | 是 |
| 多轮编排 | `conversational` | 会话状态 + 查询重写 + 证据复用 + 有界补充检索 + 澄清；无通用工具 | 否 |
| 通用工具调用 | `tool_calling` | 通用 Agent 工具循环，知识库查询作为一个只读 `AITool` | 否 |

---

## 4. 技术选型

| 层级 | 组件 | 版本 / 说明 | 许可 |
|---|---|---|---|
| 运行时 / UI | .NET 10、WPF + MVVM | `net10.0-windows`，已有；不引入跨平台 UI | MIT |
| 宿主 / DI / 配置 | Microsoft.Extensions.Hosting / Configuration / Logging | 已有 10.0.16 | MIT |
| Agent 编排 | **Microsoft.Agents.AI** | 已有 **1.29.0**；使用 `ChatClientAgent`、`ChatClientAgentOptions`、`TextSearchProvider`、`AIContextProvider` | MIT |
| 模型抽象 | **Microsoft.Extensions.AI.OpenAI** | 已有 **11.1.0**；`IChatClient`，两种端点工厂见宿主 | MIT |
| 模型来源 | RackAgent 默认模型 / 可选 `CaptionModel` | 任意已配置的 OpenAI 兼容（含 Ollama、vLLM）或 Responses 提供商；不新增 Ollama SDK | 按服务/模型许可 |
| Word 解析 | **DocumentFormat.OpenXml** | 新增；读取 `.docx` 正文、关系与 `word/media`；不使用 COM / Word 自动化 | MIT |
| PDF 文本解析 | **PdfPig**（UglyToad.PdfPig，NuGet `PdfPig`） | 新增；文本层、字符位置、扫描件检测、内嵌图片对象 | Apache-2.0 |
| PDF 页面图像（可选） | **Docnet.Core** | 新增、默认不启用；开启 `RenderPageImages` 时按页渲染 PNG，依赖捆绑的 PDFium 原生库 | MIT |
| 存储基础层 | 文件系统 + JSON | 项目自研；`System.Text.Json`，camelCase + indented | 项目自研 |
| 存储性能层 | **Microsoft.Data.Sqlite** | 新增；SQLite 原生库由 SQLitePCLRaw bundle 带入；启用 FTS5 前探针校验 | Public Domain / MIT |
| 检索增强层 | SQLite FTS5 / BM25 | SQLite 内置；`docs_fts` 仅在 `sqlite_bm25` 时创建 | Public Domain |
| 树索引 / 导航 | .NET 自研 PageIndex 风格 | 项目自研；结构化输出由 `IChatClient` 完成，不依赖 Python | 项目自研 |
| 向量 / Embedding | 无 | 一期不引入；不做 `Microsoft.Extensions.VectorData` 依赖 | — |

说明：

- 新包版本在实施第一天锁定并写入许可清单；不要用浮动版本。PdfPig / OpenXML / DocumentFormat 的 API 以锁定的 NuGet 版本为准。
- PdfPig 只读 PDF，不编辑、不生成 PDF；Docnet.Core 仅在可选页面渲染时使用，不承担主解析。
- 不使用 MuPDF.NET、iText 等 AGPL 组件，不引入 Python 运行时。Semantic Kernel 已进入维护模式、AutoGen 仓库已归档，新能力继续用 MAF。
- SQLite 的 FTS5 是编译选项，不是自带保证：初始化 `sqlite_bm25` 时执行 `SELECT sqlite_compileoption_used('ENABLE_FTS5')`；结果不为 1 时给出明确错误并拒绝进入 BM25 模式（可退回 `sqlite`）。

---

## 5. 存储层设计

### 5.1 设计原则

- **策略 + 管道**：`IStorageLayer` 统一 `WriteAsync / DeleteAsync / RebuildAsync`；`StoragePipeline` 按 JSON → SQLite → BM25 顺序执行；工厂按 `StorageType` 决定组合。
- **仓储**：`KnowledgeQaCatalog`（列表/状态）、`TreeRepository`、`ChunkRepository`、`ImageRepository`、`DocRepository` 等接口隔离读取；有 SQLite 时由其仓储实现，纯 JSON 时由 JSON 仓储实现，二者输出必须等价。
- **单一真源**：所有文档先完整写 JSON 基础层；SQLite / FTS5 是从 JSON 可重建的派生数据。任何派生层缺失或损坏时不丢原始入库结果。
- **依赖校验**：`StorageType=json` 只用 JSON；`sqlite` = JSON + SQLite；`sqlite_bm25` = JSON + SQLite + FTS5。不存在“启用 SQLite 但没启用 JSON”的合法状态，因此不需要额外的运行时布尔依赖校验。
- **单一写者**：应用单实例互斥体保证只有一个 RackAgent 进程；库内用异步写锁（`SemaphoreSlim(1,1)`）串行化导入/删除/重建；检索读不阻塞长写（SQLite WAL + 快照读）。
- **隔离**：知识库独立于 `conversations/`、`settings.json`；删除文档不会删会话。

### 5.2 知识库根与目录布局

知识库根 = `Path.Combine(AppContext.BaseDirectory, "knowledge")`。在单文件发布下 `AppContext.BaseDirectory` 就是 `RackAgent.exe` 所在目录，因此**预处理完成后的 `knowledge\` 目录可以与 exe 一起打包发布**；JSON/SQLite/图片里只存相对知识库根的路径，整个目录随 exe 挪到另一台机器也仍然可用。测试或隔离运行时用环境变量 `RackAGENT_KNOWLEDGE_DIR` 覆盖根目录（优先级最高）。设置、凭证、会话仍保存在 `%AppData%\RackAgent`（`AppDataPaths.Root`，`RackAGENT_DATA_DIR` 可覆盖）；**知识库不使用 `AppDataPaths.Root`，也不使用 `RackAGENT_DATA_DIR`**。

```text
<RackAgent.exe 所在目录>\
├─ RackAgent.exe / RackAgent.dll / ...   # 发布产物
├─ appsettings.json                      # 既有默认配置（随发布）
└─ knowledge\                            # 知识库根；可随 exe 一起发布
   ├─ library\
   │   ├─ catalog.json                   # 文档清单 + 状态（原子写）
   │   └─ sources\{docId}\{原文件名}     # 导入时复制的原始文件（只读留档）
   ├─ storage\
   │   └─ json\{docId}\
   │         doc.json
   │         tree.json
   │         chunks.json
   │         images.json
   ├─ images\
   │   └─ {docId}\
   │         page_001\img_001.png        # PDF 页面图片（真实扩展名）
   │         word\img_001.emf            # Word 图片（无页码，按关系定位）
   ├─ index\
   │   └─ knowledge.db                   # 仅 sqlite / sqlite_bm25 创建
   └─ staging\{jobId}\                  # 导入中的临时文件；成功后换入正式目录，失败清理
```

约定：

- **发布流程**：在开发/构建机器完成文档入库并确认 `catalog.json` 中的文档为 `ready` 后，把整个 `knowledge\` 目录与发布产物一起复制/打包（例如发布脚本将 `<publish>\knowledge` 一并输出）。运行时无需重新解析，也不需要用户机器再配置路径。升级 exe 时 `knowledge\` 是用户知识数据，发布脚本不得删除或覆盖；新知识版本由管理员显式替换目录或通过导入流程更新。
- **可写性**：默认发布到可写目录（便携目录/用户目录），导入、删除、重建索引与 SQLite WAL 都需要写 `knowledge\`。若 exe 所在目录只读（例如装在 `Program Files`）：读取纯 JSON 知识库可以工作，但导入/删除/重建等写操作应在 UI 明确提示“exe 所在目录不可写，请移动到可写目录或授予写权限”，**不得静默改存到 AppData 或用户目录**。`sqlite` / `sqlite_bm25` 模式还需要写 `knowledge.db`（及 WAL/SHM 临时文件），因此只读发布时建议使用 `json` 模式或把整个应用放到可写位置。
- JSON / SQLite / `image_ids_json` 中保存的路径一律是**相对 `knowledge` 根**的相对路径（如 `images/{docId}/page_001/img_001.png`），复制整个知识库目录仍可用。
- 新模块 JSON（catalog、doc/tree/chunks/images）采用 camelCase + indented（沿用 `ConversationStore` 的序列化风格）；`AppSettings` 配置仍是 PascalCase（沿用 `appsettings.json`）。
- 旧版本不搬迁：同一 `docKey` 的新版本入库后旧文档仅置 `isActive=false`，文件仍在原 `{docId}` 目录，便于审计/回退和旧引用截图仍可显示；删除是显式操作。
- 所有 `.tmp` 使用“写临时文件 → `File.Move(overwrite: true)`”原子替换；目录使用 staging → rename（与现有 `ConversationStore` 一致）。

### 5.3 层一：文件系统 + JSON（基础层，始终启用）

**职责**：保存可审计的树、父/子块、图片元数据和源文件；它也是 SQLite / BM25 的重建来源。

每个 `{docId}` 目录四个文件：

| 文件 | 内容 |
|---|---|
| `doc.json` | 文档级元数据（camelCase）：`schemaVersion/docId/docKey/title/moduleName/docType/version/summary/sourceFile/sourceSha256/locatorKind/createdAt/indexedAt` 等 |
| `tree.json` | 嵌套树：`schemaVersion/docId/locatorKind/roots[]`；节点含 `nodeId/title/sectionPath/locator{start,end}/summary/children[]`；`imageIds` 可放节点级关联（见 §7.4） |
| `chunks.json` | `{ "schemaVersion": 1, "docId": "…", "chunks": [ … ] }`；每个块含 `chunkId/parentId/docId/nodeId/chunkKind/ordinal/sectionPath/locatorStart/locatorEnd/text/imageIds[]` |
| `images.json` | `{ "schemaVersion": 1, "docId": "…", "images": [ … ] }`；字段与 SQLite `images` 表一致，另含 `storagePath`（相对 `knowledge` 根） |

`tree.json` 示例（PDF；Word 时 `locatorKind` 为 `paragraph`，`locator` 语义见 §7.4）：

```json
{
  "schemaVersion": 1,
  "docId": "9f2c4b7a8e6d4f1c9a0b3c5d7e8f9012",
  "locatorKind": "page",
  "roots": [
    {
      "nodeId": "n0001",
      "title": "第一章 概述",
      "sectionPath": "第一章 概述",
      "locator": { "start": 1, "end": 3 },
      "summary": "本章介绍仪器基本组成与操作前检查。",
      "children": [
        {
          "nodeId": "n0002",
          "title": "1.1 仪器组成",
          "sectionPath": "第一章 概述 > 1.1 仪器组成",
          "locator": { "start": 1, "end": 2 },
          "summary": "主机、显示器与探头接口的位置与名称。",
          "children": []
        }
      ]
    }
  ]
}
```

`catalog.json` 是轻量的库清单（`schemaVersion` + `documents[]`），记录 `docId / docKey / title / moduleName / docType / version / isActive / status / error / sourceFile / sourceSha256 / locatorKind / createdAt / indexedAt`。`status` 取值 `indexing | ready | failed`；只有 `ready && isActive` 参与检索。`catalog.json` 损坏时可按 `storage/json/*/doc.json` 重建（类似现有 `ConversationStore` 的索引重建）。

适用场景：开发验证期、文档较少、需要直接查看树/块/图片元数据与人工审计。

### 5.4 层二：SQLite（性能层）

**启用条件**：`StorageType` 为 `sqlite` 或 `sqlite_bm25`。启用前 JSON 基础层必须已有同一文档（由 `KnowledgeQa.ReindexAsync` 从 JSON 生成，见 §5.6）。

- `Microsoft.Data.Sqlite` 打开 `index/knowledge.db`；每个连接执行 `PRAGMA foreign_keys=ON;`；连接池默认即可；数据库级 `journal_mode=WAL`（初始化时设置一次）。
- 表：`meta`（schema_version 等）、`docs`、`trees`、`chunks`、`images`；FTS 表见 §5.5。DDL 见 §7.2。
- 写文档：一个 `BEGIN IMMEDIATE … COMMIT` 事务内 `INSERT docs`、`trees`、`chunks`、`images`；任一失败整滚；删除同理。不要在事务里调用慢模型或文件 IO。
- `sqlite` 模式下读路径优先 SQLite；若 SQLite 正在重建或校验失败则回退 JSON 基础层（只记录警告），保证仍能回答。`json` 模式不打开数据库文件。
- SQLite 层的价值：结构化筛选/事务、比大量小 JSON 文件更快的候选/树读取，以及作为 BM25 的唯一基座；不改变“JSON 是事实来源”的定位。

### 5.5 层三：SQLite + BM25（检索增强层）

**启用条件**：`StorageType=sqlite_bm25`（默认不是它，默认是 `json`）。此时同时拥有前两层。

- SQLite FTS5 虚表 `docs_fts`，只索引 `docs` 的文档级字段（`title / module_name / summary / doc_type`），**不做切块级分数融合**。
- `doc_id UNINDEXED` 列随行存储，使 `SELECT doc_id FROM docs_fts` 能直接返回文档 ID，并支持 `ORDER BY bm25(docs_fts)`。
- 只保留 `is_active=1` 的文档参与排序；非活动版本从 FTS 删除或查询时 join `docs` 过滤。
- 查询串必须来自应用层 `IKnowledgeQaTokenizer`（CJK 二元切分 + 拉丁词小写化），**禁止把用户原文直接拼进 `MATCH`**；token 逐个用双引号包裹、以 `OR` 连接，排序显式 `ORDER BY bm25(docs_fts)`（FTS5 的 bm25 越小越相关）。
- 关闭（`json` / `sqlite`）时不存在 `docs_fts`（不创建；从 bm25 降级时按 §5.6 删除）、不写入、不查询；对非 BM25 链路零影响。
- BM25 只做**文档级初筛**，取 `top MaxCandidateDocs`（默认 3）份文档；真正的章节定位仍由树导航完成。没有候选文档就按零命中拒答，不再调用生成模型。

BM25 参数：一期使用 FTS5 内置 `bm25(docs_fts)` 的默认值（SQLite 文档默认 `k1=1.2`、`b=0.75`）。注意 FTS5 `bm25(table, w1, …)` 的额外参数是**列权重**，不是 `k1` / `b`；“把 k1 调到 2.0–2.5”不能通过内置函数参数直接实现。若以后确需调整 k1/b，需自定义 SQLite ranking function，属于后续优化，不纳入本期；本期只用默认打分与可选的列权重。

适用场景：文档数量多（如超过数十份）、跨文档查询频繁、需要按关键词先收敛候选文档时。

### 5.6 读路径、层级切换与重建

| 读/写能力 | `json` | `sqlite` | `sqlite_bm25` |
|---|---|---|---|
| 写 JSON 基础层 | 是 | 是 | 是 |
| 写 SQLite 表 | 否 | 是（派生，可重建） | 是（派生，可重建） |
| 写 `docs_fts` | 否 | 否 | 是（派生，可重建） |
| 候选文档 | catalog 全量活动文档 | 同左或 SQLite `docs` | `docs_fts` topN → 再树导航 |
| 树 / 父块读取 | JSON 仓储 | SQLite 仓储（不可用时回退 JSON） | SQLite 仓储 |
| 删除 | 删 JSON/图片/源文件/catalog | 再加 SQLite 事务删除 | 再加 FTS 行删除 |

切换与重建：

1. **允许随时改 `StorageType`**（保存设置时）。升级：`json → sqlite` 或 `sqlite → sqlite_bm25` 需要从 JSON 基础层建立缺失的派生数据；由 `KnowledgeQaReindexService` 在后台执行，显示进度，不阻塞 UI。
2. **降级**必须移除不再启用的派生对象（它们都可从 JSON 重建）：`sqlite_bm25 → sqlite` 时 `DROP TABLE IF EXISTS docs_fts`，保留其余 SQLite 表继续使用；`sqlite* → json` 时删除 `index/knowledge.db` 并停止打开它（下次升级由 JSON 重建）。这样“关闭 BM25 时没有 `docs_fts`”是数据库的真实状态，而不只是不查询它；任何降级都不删除 JSON/图片/源文件。
3. **校验**：启动或切换时比对 `meta.schema_version`、JSON/catalog 中 `ready` 文档集合与 SQLite `docs` 集合；不一致触发重建。重建期间检索优先读已验证的 JSON。
4. **重建**是幂等的：`RebuildSqliteAsync()` 在事务中重建 `docs/trees/chunks/images`（或按文档 upsert），再（如为 bm25）删除并重建 `docs_fts`；任一阶段失败保留 JSON，并在 UI 标记“索引重建失败”。
5. **切换写顺序**：新文档入库恒先写 JSON，再写启用的派生层，最后才把 catalog 置 `ready`。若 SQLite 写失败，事务回滚、catalog 标 `failed` 并保留 JSON 文件供重试/重建；文档不进入检索。

---

## 6. 配置与启用关系

### 6.1 `KnowledgeQaOptions`（新增，位于 `RackAgent/Models/KnowledgeQaOptions.cs`）

```csharp
public sealed class KnowledgeQaOptions
{
    public bool Enabled { get; set; } = false;            // 默认关闭，不影响普通模式
    public string ApplicationMode { get; set; } = "fixed_pipeline"; // fixed_pipeline | conversational | tool_calling
    public string StorageType { get; set; } = "json";      // json | sqlite | sqlite_bm25
    public int TopKChapters { get; set; } = 3;             // 每次回答最多注入的父块数
    public int MaxCandidateDocs { get; set; } = 3;         // 树导航前最多候选文档数
    public int MaxNavigationDepth { get; set; } = 4;       // 树逐层下钻最大深度
    public int MaxNodesPerLevel { get; set; } = 24;        // 单次导航提示中最多展示的候选节点数
    public int RecentTurns { get; set; } = 0;              // 模式一：0=仅本轮问题；可设 1-2 补全指代
    public int ConversationHistoryTurns { get; set; } = 3; // 模式二：查询理解使用的历史轮数 0-6
    public bool EnableQueryRewrite { get; set; } = true;   // 模式二：是否使用查询理解/重写
    public bool ReusePreviousEvidence { get; set; } = true;// 模式二：是否按引用复用上一轮证据
    public int MaxSupplementalRetrievalRounds { get; set; } = 1; // 模式二：补充检索最大轮数 0-3
    public bool EnableClarification { get; set; } = true;  // 模式二：信息不足时是否允许澄清提问
    public int MaxKnowledgeToolCalls { get; set; } = 3;    // 模式三：单轮知识库工具调用上限 1-8
    public int MinImageSide { get; set; } = 80;            // 小于该边长（像素）的图片视为装饰
    public bool RenderPageImages { get; set; } = false;    // 可选：Docnet.Core 逐页渲染
    public ModelReference? CaptionModel { get; set; }      // null=不做 VLM caption；否则必须是已配置的视觉模型
    public string? ModuleFilter { get; set; }              // null/空=全部模块；非空按 module_name 精确过滤

    public KnowledgeQaOptions Clone() => new()
    {
        Enabled = Enabled,
        ApplicationMode = ApplicationMode,
        StorageType = StorageType,
        TopKChapters = TopKChapters,
        MaxCandidateDocs = MaxCandidateDocs,
        MaxNavigationDepth = MaxNavigationDepth,
        MaxNodesPerLevel = MaxNodesPerLevel,
        RecentTurns = RecentTurns,
        ConversationHistoryTurns = ConversationHistoryTurns,
        EnableQueryRewrite = EnableQueryRewrite,
        ReusePreviousEvidence = ReusePreviousEvidence,
        MaxSupplementalRetrievalRounds = MaxSupplementalRetrievalRounds,
        EnableClarification = EnableClarification,
        MaxKnowledgeToolCalls = MaxKnowledgeToolCalls,
        MinImageSide = MinImageSide,
        RenderPageImages = RenderPageImages,
        CaptionModel = CaptionModel?.Clone(),
        ModuleFilter = ModuleFilter,
    };
}
```

`AppSettings` 增加 `public KnowledgeQaOptions KnowledgeQa { get; set; } = new();`，并列入 `Clone()`。`ModelReference` 已有 `Clone()` 可复用。配置字段使用 PascalCase，与现有 `appsettings.json` 一致。

### 6.2 配置示例

`RackAgent/appsettings.json` 的 `RackAgent` 节新增（其余默认/工具配置不变）：

```json
{
  "RackAgent": {
    "KnowledgeQa": {
      "Enabled": false,
      "ApplicationMode": "fixed_pipeline",
      "StorageType": "json",
      "TopKChapters": 3,
      "MaxCandidateDocs": 3,
      "MaxNavigationDepth": 4,
      "MaxNodesPerLevel": 24,
      "RecentTurns": 0,
      "ConversationHistoryTurns": 3,
      "EnableQueryRewrite": true,
      "ReusePreviousEvidence": true,
      "MaxSupplementalRetrievalRounds": 1,
      "EnableClarification": true,
      "MaxKnowledgeToolCalls": 3,
      "MinImageSide": 80,
      "RenderPageImages": false,
      "CaptionModel": null,
      "ModuleFilter": null
    }
  }
}
```

用户 `%AppData%\RackAgent\settings.json` 内的 `KnowledgeQa` 同构（保存后为 PascalCase）。启用图片描述时应把 `CaptionModel` 指向真实存在的视觉模型，例如：

```json
"CaptionModel": { "ProviderId": "local-vlm", "ModelId": "qwen2.5-vl:7b" }
```

`ProviderId` 必须在 `Providers` 中存在且已保存 API Key；模型必须真的接受图片输入。若提供商的 Responses / Chat Completions 端点不支持图片，caption 阶段失败并降级为“无 caption”，不阻断入库（见 §8.3）。

### 6.3 配置落点与保存陷阱

| 文件 | 必须改动 |
|---|---|
| `RackAgent/Models/AppSettings.cs` | 增加 `KnowledgeQa` 属性；`Clone()` 复制 `KnowledgeQa.Clone()` |
| `RackAgent/Models/KnowledgeQaOptions.cs` | 新增（上节） |
| `RackAgent/appsettings.json` | 增加 `RackAgent.KnowledgeQa` 默认节；默认 `Enabled=false`、`StorageType=json` |
| `RackAgent/Services/SettingsStore.cs` | 用户文件没有 `KnowledgeQa` 时继承 appsettings 的默认节（不能因为属性初始化器的新实例覆盖掉管理默认值）；读取后对 `StorageType`、`ModuleFilter` 做大小写/空白归一化（规则见 §6.4） |
| `RackAgent/ViewModels/SettingsViewModel.cs` | `Load` 保存原始 `KnowledgeQa` 到 VM；`SaveAsync` 构造 `new AppSettings` 时必须带上 `KnowledgeQa = this.knowledgeQa.Clone()`（或从 `_settingsStore.Load()` 取回原对象后更新 UI 可见字段），并校验新增参数 |
| `RackAgent/Views/SettingsWindow.xaml` | 增加「知识库问答」TabItem（至少：启用开关、库入口、只读信息；见 §11.1） |

**这是新增配置最容易被现有代码静默丢掉的地方**：`SettingsViewModel.SaveAsync` 第 285–304 行只复制 `DefaultModel/Providers/SystemPrompt/Temperature/MaxOutputTokens/ToolSets`，新属性如果不加进去，用户保存一次设置 `KnowledgeQa` 就回到默认。反之，`SettingsStore.Load` 的旧用户文件反序列化后新属性会走 C# 初始化器，因此默认值继承逻辑也要显式处理。验收必须覆盖“改模型/工具后保存，再读 `KnowledgeQa` 不丢”。

### 6.4 校验与启用规则

- `ApplicationMode` 归一化为小写，只接受 `fixed_pipeline`、`conversational`、`tool_calling`；其他值视为配置错误，**不静默回退到 `fixed_pipeline`**（默认值只在用户未配置时生效）。模式校验与 `StorageType` 共用“保存前 + 运行防御”两道校验；`Enabled=false` 时不影响普通模式运行，但配置值本身仍需合法。
- `StorageType` 归一化为小写，只接受 `json`、`sqlite`、`sqlite_bm25`；其他值（含拼写错误）视为配置错误，**不静默降级成 json**。校验必须有两道：
  1. **保存前**：`SettingsViewModel.SaveAsync` 在 `_settingsStore.Save(settings)` 之前调用同一个 `KnowledgeQaOptions.Validate()`；失败时设置 `StatusMessage` 并 `return`，不保存、不关闭设置窗口。现有 `SaveAsync` 在 `_settingsStore.Save` 后无条件 `RequestClose(true)`，而 `AgentService.ApplySettingsAsync` 会捕获 AgentFactory 的异常而不重抛——只靠后者会出现“非法配置已写盘、窗口已关、Agent 却没建起来”。因此保存前校验是必须的，不能只写在 `ApplySettingsAsync`。
  2. **运行防御**：`AgentFactory` / `ApplySettingsAsync` 再校验一次（手改 `settings.json`、旧版本配置或代码调用时兜底）；非法时沿用现有行为由 `AgentService` 捕获为 `_lastError`，Agent 不可用并提示原因，直到修正。
- `TopKChapters` ∈ [1, 5]；`MaxCandidateDocs` ∈ [1, 5]；`MaxNavigationDepth` ∈ [1, 6]；`MaxNodesPerLevel` ∈ [8, 64]；`RecentTurns` ∈ [0, 2]；`MinImageSide` ∈ [0, 512]。越界给出明确中文校验消息；保存前校验失败不落盘，不继续建 Agent。`SettingsWindow` 的保存失败必须留在窗口内（`RequestClose` 仅在保存且 `ApplySettingsAsync` 成功后触发；若同时把 `ApplySettingsAsync` 改为返回结果，以其成功为准）。
- 新增模式相关范围：`ConversationHistoryTurns` ∈ [0, 6]；`MaxSupplementalRetrievalRounds` ∈ [0, 3]；`MaxKnowledgeToolCalls` ∈ [1, 8]。这些字段无论当前模式是否使用都必须合法并随 `Clone()` / 设置保存完整保留；模式一忽略 `ConversationHistoryTurns` 等模式二字段，模式三忽略 QA 严格拒答/历史过滤相关字段，但不得因字段闲置而丢失。
- `Enabled=false` 时不做知识库初始化、不校验存储模式、不打开 SQLite；普通模式照旧。`Enabled=true` 时先做配置校验，再加载知识库并创建 QA 运行时；无任何 ready 文档是允许的（首个问题返回“未找到依据”，并提示先导入文档）。
- `CaptionModel` 无效 / 不支持图片不使 `ApplySettingsAsync` 失败；它只是在入库 caption 阶段记录警告并跳过（caption 是可选增强）。但 `ProviderId` 对应的提供商/模型不存在时，UI 应在保存或入库时提示，避免静默误以为有 caption。
- `ModuleFilter` 非空时只把这个模块的 `ready && active` 文档作为候选；默认 `null` 即全库。模块过滤是配置级功能，本期不单独做 UI 选择器。

---

## 7. 核心数据模型

### 7.1 文档标识与版本

- `docId`：导入时生成的 `Guid.NewGuid().ToString("N")`；同时是目录名、SQLite 主键、引用里的文档 ID。
- `docKey`：同一文档组（同一文档的不同版本）的稳定键，由应用规范化 `title`（去首尾空白、合并连续空白、忽略大小写）与可选 `moduleName` 生成；一期可用规范化标题即可，`moduleName` 参与避免同名不同模块冲突。实现放在 `KnowledgeQaIdentity.NormalizeKey(title, moduleName)`。
- `version`：由导入者填写（必填，非空字符串）；不做语义版本比较，不自动解析文件名。当前活动版本只是 `isActive=true` 的文档。
- `sourceSha256`：原始文件的 SHA-256。相同 `sourceSha256` 已在库中（任意版本）→ 直接提示“该文件已导入”，不创建新文档。
- 导入时若同 `docKey` 已有活动文档且 SHA 不同：UI 明确询问“作为新版本替换现有文档？”；确认后新文档入库为活动，旧文档 `isActive=false`（保留归档），否则不导入。**不会让两个版本同时成为候选**，避免新旧版本混杂进入检索。
- 定位符：`locatorKind ∈ {page, paragraph}`。PDF 的 `start/end` 是 1 起始物理页码，`start<=end`；Word 的 `start/end` 是按文档正文顺序展平后的 1 起始段落块序号（正文段落 + 表格行文本块；页眉页脚不计）。Word 不产生页码字段；引用卡片显示章节路径与段落锚点（可只展示章节）。
- 时间戳统一 `DateTimeOffset` 的 ISO 8601 字符串。

### 7.2 SQLite DDL（仅 `sqlite` / `sqlite_bm25` 创建）

```sql
PRAGMA foreign_keys = ON;

CREATE TABLE IF NOT EXISTS meta (
    key   TEXT PRIMARY KEY,
    value TEXT NOT NULL
);

CREATE TABLE IF NOT EXISTS docs (
    doc_id        TEXT PRIMARY KEY,
    doc_key    TEXT NOT NULL,
    title         TEXT NOT NULL,
    module_name   TEXT,
    doc_type      TEXT,
    version       TEXT NOT NULL,
    summary       TEXT,
    source_file   TEXT NOT NULL,          -- 相对 knowledge 根
    source_sha256 TEXT NOT NULL,
    locator_kind  TEXT NOT NULL CHECK (locator_kind IN ('page','paragraph')),
    is_active     INTEGER NOT NULL DEFAULT 1 CHECK (is_active IN (0,1)),
    indexed_at    TEXT NOT NULL
);
CREATE INDEX IF NOT EXISTS ix_docs_candidates ON docs(is_active, doc_key);

CREATE TABLE IF NOT EXISTS trees (
    doc_id          TEXT NOT NULL REFERENCES docs(doc_id) ON DELETE CASCADE,
    node_id         TEXT NOT NULL,
    parent_node_id  TEXT,
    ordinal         INTEGER NOT NULL,
    title           TEXT NOT NULL,
    section_path    TEXT NOT NULL,
    locator_start   INTEGER NOT NULL,
    locator_end     INTEGER NOT NULL,
    summary         TEXT NOT NULL DEFAULT '',
    image_ids_json  TEXT NOT NULL DEFAULT '[]',
    PRIMARY KEY (doc_id, node_id)
);

CREATE TABLE IF NOT EXISTS images (
    image_id      TEXT PRIMARY KEY,
    doc_id        TEXT NOT NULL REFERENCES docs(doc_id) ON DELETE CASCADE,
    page_no       INTEGER,                -- Word 图片为 NULL
    section_path  TEXT,
    bbox_json     TEXT,                   -- PDF 坐标；Word 可为 NULL
    width         INTEGER NOT NULL,
    height        INTEGER NOT NULL,
    format        TEXT NOT NULL,
    sha256        TEXT NOT NULL,
    storage_path  TEXT NOT NULL,          -- 相对 knowledge 根
    caption       TEXT,
    caption_model TEXT,
    UNIQUE (doc_id, sha256)
);
CREATE INDEX IF NOT EXISTS ix_images_doc_page ON images(doc_id, page_no);

CREATE TABLE IF NOT EXISTS chunks (
    chunk_id        TEXT PRIMARY KEY,
    parent_id       TEXT REFERENCES chunks(chunk_id) ON DELETE CASCADE,
    doc_id          TEXT NOT NULL REFERENCES docs(doc_id) ON DELETE CASCADE,
    node_id         TEXT NOT NULL,
    chunk_kind      TEXT NOT NULL CHECK (chunk_kind IN ('parent','child')),
    ordinal         INTEGER NOT NULL,
    section_path    TEXT NOT NULL,
    locator_start   INTEGER NOT NULL,
    locator_end     INTEGER NOT NULL,
    text            TEXT NOT NULL,
    image_ids_json  TEXT NOT NULL DEFAULT '[]',
    UNIQUE (doc_id, node_id, chunk_kind, ordinal)
);
CREATE INDEX IF NOT EXISTS ix_chunks_node ON chunks(doc_id, node_id);
```

说明：

- `chunks` 用整数 `locator_start/end` 与 `image_ids_json`，可正确排序与过滤；`doc_type/module_name/version` 通过 `JOIN docs` 取得，不在 `chunks` 里重复存。
- `chunks.parent_id` 自引用 `chunks(chunk_id)`；父块 `parent_id IS NULL`、`chunk_kind='parent'`；子块指向所属父块、`chunk_kind='child'`。
- `trees.image_ids_json` 与父块 `chunks.image_ids_json` 表示该节点/块关联的图片；文档级重建以 JSON 中的 `tree.json` / `chunks.json` / `images.json` 为准，SQLite 只是投影。
- 初始化成功后写入 `meta.schema_version = '1'`（或与代码常量一致）。低于当前版本时按 §5.6 重建，不能直接读旧 schema。
- `meta` 还可存 `indexed_source_digest` 等校验信息；具体键由实现固定，不写用户数据。

### 7.3 FTS5（仅 `sqlite_bm25`）

```sql
CREATE VIRTUAL TABLE IF NOT EXISTS docs_fts USING fts5(
    doc_id UNINDEXED,
    title,
    module_name,
    summary,
    doc_type,
    tokenize = 'unicode61'
);
```

- 入库时把 `title / module_name / summary / doc_type` 经过 `IKnowledgeQaTokenizer.TokenizeForIndex()` **预分词**，以空格连接的词元写入 FTS 对应列（FTS 表只用于检索，不用于展示；展示读 `docs`）。
- `doc_id UNINDEXED` 让 `ORDER BY bm25(docs_fts)` 的结果能直接取到文档 ID（FTS 表仅用于检索，不用于展示）。
- 中文分词策略（一期自研、不引入分词运行时依赖）：统一 NFKC、转小写；拉丁字母数字按连续段取出；CJK 连续串取**重叠二元组**（单字串保留单字）；丢弃空白与标点。索引与查询使用同一 tokenizer；可选词典最大匹配作为加分项，不是前提。
- 查询 SQL 形态（`$q` 为空白连接的、已加引号的 token 或 `OR` 表达式，**绝不**是用户原文）：

```sql
SELECT d.doc_id
FROM docs_fts
JOIN docs d ON d.doc_id = docs_fts.doc_id
WHERE docs_fts MATCH $q
  AND d.is_active = 1
ORDER BY bm25(docs_fts)
LIMIT $limit;
```

应用层把查询 token 格式化为每个都双引号包裹的 token，再用 ` OR ` 连接；token 字符集受控。禁止直接把用户输入拼进 `MATCH`。对错误码、参数名等单 token 查询同样安全。

### 7.4 定位符、图片关联、父子块与切块参数

- **父块与可作答节点**：每个树节点一个父块，`text` = 该节点整个子树范围（含自身直属内容与所有子节点内容）的完整章节原文；caption 按其在原文中的位置并入（如段落内原图位置后追加 `【图：…】`）。**一期只把叶子节点（`children.Count == 0`）的父块作为证据返回给模型；内部节点只用于导航**——内部节点的完整子树父块仍保留在 JSON/SQLite 中供审计与续写，但可能很大、永不注入。父块的 `imageIds` = 该子树命中的全部图片（按阅读顺序去重）。任何**叶子父块**都必须 ≤ `MaxParentChunkChars`；超限叶子按 §8.5 / §9.4 的规则转为带合成叶子子节点的内部节点，不允许用截断后的父块参与检索。
- **子块**：同一节点父块文本的滑动窗口：目标长度 300–600 字符，相邻窗口重叠为前一块的 10%–20%；优先在段落/句末边界断开，不拆开数字、单位与错误码 token。子块只存 JSON/SQLite，**一期检索不返回子块**（为后续切块级召回预留，避免与 BM25 文档级职责混淆）。
- `chunkId` 规则可固定为 `"{docId}:{nodeId}:p"`（父）与 `"{docId}:{nodeId}:c:{ordinal:0000}"`（子）；`ordinal` 从 0 递增。`locator_start/end` 取自节点的定位符；子块继承父节点定位符（不细到行）。
- **PDF**：`locatorKind=page`，页范围来自树节点的起止页；引用显示“第 x 页”或“第 x–y 页”。`images.page_no` 为实际页码；`bbox_json` 为坐标（若 PdfPig 无法给出则为 NULL）。
- **Word**：`locatorKind=paragraph`，`locator_start/end` 是展平块序号，引用显示章节路径（可附“段落 a–b”作为调试信息，不作为用户制式页码）；`images.page_no=NULL`，图片通过 `document.xml` 中 `a:blip/@r:embed` 的关系 ID 定位到所在段落，再归属最近章节。没有 `word/media` 对应的图片（页眉 logo 等）不抽取或标为装饰并过滤。
- **图片关联**：PDF 按图片所属页与节点页范围相交；Word 按图片所属段落与节点范围相交；再取子树并集生成 `image_ids`。统一使用 `imageIds` / `image_ids_json` 命名。
- `sectionPath` 用树路径拼接（如 `第三章 校准 > 3.2 零点校准`）；同名章节靠 `nodeId` 区分。`summary` 是 LLM 生成的目录摘要，不参与答案原文，只用于导航。

---

## 8. 离线入库流程

入库是后台异步作业，返回 `KnowledgeQaIngestProgress`（阶段、百分比、消息）并从 `IProgress<T>` 上报 UI；随时可取消。流水线顺序固定：**树解析与图片理解都必须在切块之前完成**（两者可在解析之后并行）。任一文档失败不能影响已有库与正在进行的问答。

### 8.1 阶段与状态机

```text
Queued → Parsing → ExtractingImages → BuildingTree ─┐
                         │                           ├→ Chunking → Writing → Ready
                         └→ Captioning（可选）──────┘
任意阶段异常 → Failed（error 写入 catalog）；取消 → Cancelled（清理 staging）
```

`catalog.status` 只有 `indexing / ready / failed` 对 UI 与检索可见；`Queued/Parsing/…` 的细阶段通过进度事件展示，不写入最终 status。取消的作业清理 `staging`，删除本次新建的 catalog 条目（若已写入）；替换版本时旧活动文档保持原样，直到新文档真正晋升为 `ready`。失败与取消都不进入检索。

导入前预检（失败立即返回、不写 staging）：

1. 扩展名 `.docx`（不区分大小写）或 `.pdf`；文件存在、可读、非空、大小在合理上限内（上限作为实现常量记录，默认可按 200 MB 提示）。
2. 默认模型已配置且可用（没配默认模型时无法做树生成，明确提示“请先在设置中配置默认模型”）。
3. `docKey` 冲突 / SHA 重复处理：SHA 相同直接报告“已导入”；同 key 不同 SHA 需用户确认替换（`request.ReplaceExistingVersion=true` 才继续）。
4. 参数：`title` 非空（默认取文件名去扩展名），`version` 非空；`moduleName/docType` 可为空。

### 8.2 解析与扫描件检测

**Word（`.docx`）**

- OpenXML 打开主文档部件 `word/document.xml`；按正文顺序读取段落、表格单元格文本（表格行作为展平文本块），识别 `Heading1`–`Heading9`/标题样式作为树生成的提示（不是树的唯一依据）；页眉 `header*.xml`、页脚 `footer*.xml` 不参与正文。
- 展平块序号从 1 开始，作为 Word 的 `locator_start/end`；章节标题、空段落也占序号（保证定位可复现）。不要声称有真实页码。
- 通过 `MainDocumentPart.Document.Body` 中的 `a:blip` 关系 ID 关联 `word/media`，得到“图片属于哪一段落/章节”；不能只扫 media 目录，否则 caption 无法正确挂到节点。
- 不支持的公式/域、文本框内文本可尽量提但在一期不承诺完整；不要因单个不认识的对象中断整篇（除非主文档无法解析）。

**PDF（`.pdf`）**

- PdfPig 打开文档；逐页统计可提取的非空白字符数（`page.Letters`）。**扫描件检测**：默认阈值 20 字符/页；若整份文档平均非空白字符 < 20，或存在“页面含位图且可提取字符 < 20”的疑似扫描页 → 抛出 `ScanNotSupportedException`，异常消息列入页码（如“疑似扫描页：第 3、7 页；本版本不支持 OCR”）。
- 在写入任何正式索引之前完成检测；失败文档状态 `failed`，不创建 ready 记录、不参与检索；**不静默跳过页面、不 OCR**。加密/需要密码的 PDF 同样明确报错。
- 文本按阅读顺序提取；双栏等复杂版面的一期阅读顺序可能不完美，记录在已知限制。PDF 的 `page_no` 为 1 起始物理页；`locatorKind=page`。
- 一期不做 PDF 编辑或重写；PdfPig 仅用于读取。

### 8.3 图片抽取、过滤与 caption

- **PDF 内嵌图**：`page.GetImages()` 读取图像对象；按对象标识/引用去重，再按解码后字节或原始字节的 SHA-256 二次去重（同一文档内相同图片只保留一条）。解码不支持的格式记警告并跳过该图（不阻断文档）。
- **PDF 页面渲染（可选）**：`RenderPageImages=true` 时，用 Docnet.Core 对每页渲染 PNG（`page_render` 来源，与原嵌入图按内容去重），用于矢量/复杂截图的页面级补充；默认关闭，开启会显著增加图片数量和 caption 成本。原生 PDFium 库须随包分发（见 §13）。
- **Word 图片**：按 §8.2 的关系关联读取内嵌图片；统一复制/解码到 `images/{docId}/word/img_XXX.{ext}`（保留原格式；无法直接显示的可尝试转换，失败则跳过）。
- **过滤**：宽或高小于 `MinImageSide`（默认 80 px）的图标、线条、装饰图不进入 `images`；无法解码、缺失关系的图片跳过并记日志。不允许“看不到就当成 0 张图”影响正文。
- **落盘与元数据**：写 `images.json` + 启用的 SQLite `images` 表；路径相对 `knowledge` 根，记录 `width/height/format/sha256/page_no/section_path/bbox` 等；`image_id` 建议 `img_{docIdShort}_{seq}`（稳定且可引用）。
- **caption**：仅当 `CaptionModel` 非空时调用。使用已配置的视觉模型，经 `IChatClientFactory` 构造的 `IChatClient`，发送“图片 + 固定中文提示”。提示要求：客观描述界面元素、菜单、参数标签、错误码、图表轴与示意内容；不推测操作后果；不补造看不清的文字。结果写 `caption` 与 `caption_model`（`providerId/modelId`）。
- **失败策略**：任何 caption 失败（模型未配置、Key 缺失、不支持图片、超时、解析错）只记警告并把 caption 留空，**不阻断入库**；可后续重新导入/重新 caption（不在本期 UI 强制）。无 caption 的图片仍保留元数据并可在引用的来源卡片显示缩略图。
- **并入原文**：在切块之前，把每条 caption 以 `【图：{caption}】`（或 `【图：未生成描述】` 的占位）放在图片原位置/所属段落之后，写入节点原文；图像二进制自身不进索引。caption 与树生成可并行，因为树只基于解析文本与定位符。

### 8.4 树生成（PageIndex 风格）

- 输入：解析后的带定位符文本（PDF 带页码，Word 带段落序号），加上标题样式提示；不包含 caption（caption 稍后并入正文，只影响父块原文，不影响树形）。
- 通过已配置默认模型的 `IChatClient` 请求**结构化 JSON**（优先使用该模型/端点支持的 JSON schema/response format；不支持时退化为严格“只输出 JSON”的提示 + 解析）。必须校验并纠错：
  - 输出为 `roots[]` 嵌套节点，每节点 `title`、`summary`、`locator{start,end}`、`children[]`；`nodeId` 由程序按先序分配（`n0001`…），`sectionPath` 由程序按父路径生成，**不信任模型自行给出的 ID/路径**。
  - 每个节点页/段范围必须在文档范围内且 `start<=end`；兄弟节点尽量按范围顺序；不合法 JSON / 空洞范围最多重试 1 次，仍失败则文档 `failed` 并给出可读原因（不产生半棵树）。
  - 一期以“全文/按章节窗”生成；超长文档按标题线索分窗摘要再归并（具体窗口阈值在实施时以默认模型上下文确定并固化）。
- 允许在模型输出基础上做程序化修补：标题层级结合 Word 标题样式/PDF 字号粗筛；但最终树必须覆盖正文，否则视为失败。
- 树一次性生成后缓存于 `tree.json` 和 `trees` 表，不因每次提问重建。

### 8.5 清洗、切块与标注

1. **清洗**：Word 自动忽略页眉页脚；PDF 按位置/重复文本启发式去除重复页眉页脚（如每页顶部/底部重复出现的行）；不做 OCR 水印识别，无法判定的内容保留（宁可多留，不可删掉参数）。清洗只作用于进入树/块的文本，不改源文件。
2. **切块**：按 §7.4 以树节点生成父块（完整子树原文，caption 已并入），再按 300–600 字符、重叠 10%–20% 切子块；`section_path`、`locator_start/end`、`imageIds` 同步填写。切块不得跨节点边界。切块完成后执行可作答叶子约束：若某个**叶子**的父块超过 `MaxParentChunkChars`，就把该叶子节点转为内部节点，按段落/步骤边界在它下面插入若干合成叶子子节点（标题如“原标题（续一）”，locator 取对应范围），各合成叶子分别持有完整的一段原文（必要时递归拆分），并重新计算 `sectionPath`/locator/imageIds；原节点此后只作导航容器，不再被当作答案。该拆分属于树的后处理，必须在持久化树之前完成；内部节点的整棵子树父块可能超过上限，但它不参与注入。
3. **标注**：`module_name`、`doc_type`、`version` 由导入表单填写（LLM 可给建议但不作为事实）；`module_name` 默认空，`ModuleFilter` 为空时不做过滤。`doc_type` 可用于文档级过滤/展示，一期不强制枚举。
4. **父子块校验**：每个 child 必有 parent；每个节点至少一个 parent；child 文本必须是对应 parent 的连续子串（算法可验证）；父块拼接不应丢失段落。

### 8.6 写入、原子性与失败恢复

1. 在 `knowledge/staging/{jobId}/` 中生成图片与 JSON 物料；解析/树/切块失败只清理 staging，不影响旧库。
2. 新建 `docId` 目录；先完整写 `storage/json/{docId}/*.json`（临时文件 → rename），再移动图片到 `images/{docId}/`、源文件到 `library/sources/{docId}/`；新文档初始不进入 catalog。
3. 把 `catalog.json` 以新文档 `status=indexing` 写入（或在开始时插入）——它还不参与检索。
4. 若 `StorageType` 包含 SQLite：在一个事务内写 `docs/trees/chunks/images`；失败 → 回滚、catalog 标 `failed`、保留 JSON 供重试；成功后再（若 bm25）写 `docs_fts`（同事务或紧随的幂等写入，失败按重建处理）。
5. 最后原子更新 `catalog.json`：`status=ready`、`indexedAt=now`；若替换同 key 旧版本，在同一最终写入中把旧文档 `isActive=false`。只有这个操作完成后，新文档才参与检索。
6. 崩溃恢复：启动扫描 `status=indexing` 的条目——若 JSON 完整且派生层可校验则补全到 `ready`，否则标 `failed` 并提供“重试/重建”；`staging` 中无主目录可清理。删除文档：先尝试 SQLite 事务删除，成功后删 JSON/图片/源文件，最后更新 catalog（任一步失败保留可重试状态，不让 catalog 指向已删文件）。
7. 删除正在被引用的旧文档不会删会话里的来源元数据；旧会话打开时若图片路径不存在，仅显示“原图已不可用”，不能因此导致会话加载失败。

---

## 9. 在线问答流程

> 本节 §9.1–§9.7 描述共享检索/证据/来源链路，以及模式一 `fixed_pipeline` 的现行流程；启用知识库后的三种应用模式及其 Strategy 实现见 §9.8。模式二复用并扩展本节流程；模式三以工具调用替换注入与固定零命中短路。

### 9.1 触发与查询构建

- `AgentService` 仅在当前 `AgentRuntime` 带 `KnowledgeQa`（即保存设置时 `Enabled=true` 且构建成功）时走新路径；否则完全走现有 `SendAsync` 分支。
- 先发 `AgentStreamEventKind.Status`（“正在检索知识库…”），通知 UI 更新状态；随后调用 `KnowledgeQaRuntime.RetrieveAsync(query, ct)`。
- 查询构建 `QaQueryBuilder`：
  - `RecentTurns=0`（默认）：检索 query 就是本轮输入，不做额外拼接（有命中的轮次由 Agent 的会话历史维护；零命中轮次不进入模型历史，见 §9.4 的说明）。
  - `RecentTurns=1..2`：`AgentService` 在内存中保存最近用户输入环形缓冲（不是会话落盘字段），拼为“最近相关追问（仅供检索指代，不是新证据）”+ 当前输入。**缓冲区在 `ResetSessionAsync` / `RestoreSessionAsync` / `SwitchConversationAsync` 时清空**，避免跨会话泄漏。
- 不调用 `TextSearchProviderOptions.RecentMessageMemoryLimit` 做检索查询扩展；该选项在本方案里设 0（字段仍存在于 MAF，但不是本设计的查询入口）。
- 查询检索使用 `CancellationToken`（与发送共用）；用户点“停止”时预检/导航请求一并取消。

### 9.2 候选文档定位

- 从 `catalog.json` 取 `status=ready && isActive=true`；若 `ModuleFilter` 非空，再按 `moduleName` 精确（忽略大小写/去空白）过滤。这是唯一允许成为证据的文档集合。
- `StorageType=sqlite_bm25`：用 §7.3 的分词+SQL 做文档级初筛，取 `MaxCandidateDocs`（默认 3）并保持 BM25 名次；无结果 → 无命中。
- 其他模式：候选 = 全部过滤后的活动文档。若候选数 > 1，可先调用一次“文档路由”提示：给模型候选文档的标题、模块、摘要和根节点摘要，请它按与问题的相关性返回不超过 `MaxCandidateDocs` 的 docId 列表（同样校验 ID 必须存在）。若候选 ≤ `MaxCandidateDocs` 可跳过这一步省调用。**注意：无 BM25 时的路由是可选优化；最简单的一期实现可以全量进入树导航（适合文档量小的初始阶段），但应按活跃文档数设软阈值/日志警告。**
- 版本规则：旧版本（`isActive=false`）永不作为候选，不论 BM25 是否启用。

### 9.3 树导航与节点提取

**输入**：query、每份候选的 `tree.json`、父块长度（字符数）、节点摘要与定位符。**不把大段正文发给导航模型**，只给目录级的 `title/sectionPath/summary/locator/charCount`。

**有界逐层算法**（`TreeNavigator.NavigateAsync`）：

```text
可作答节点只能是叶子：模型把内部节点放进 answerNodes 时，程序不把它当答案，而是并入 drillDown 继续下钻。

对每份候选文档：
  frontier = roots（若 > MaxNodesPerLevel，用 标题+摘要 与 query 的词面得分保留前 N，并保留路径）
  for depth = 1 .. MaxNavigationDepth:
    调 IChatClient：给 query + frontier 的 {nodeId,title,sectionPath,summary,locator,charCount}
      要求只输出 JSON：{ "drillDown": [nodeId...], "answerNodes": [nodeId...], "reason": "..." }
      校验 nodeId 必在 frontier；忽略非法 ID；
      drillDown 中无 children 的叶子并入 answerNodes；
      answerNodes 中仍有 children 的内部节点并入 drillDown（不作为答案）
    answers += 合法叶子 answerNodes
    if depth == MaxNavigationDepth:
        对 drillDown 剩余的内部节点，按词面得分从其叶子后代中取最多
        (TopKChapters - answers.Count) 个作为降级命中（不再调用模型），然后 break
    if drillDown 为空: break
    frontier = drillDown 节点的 children 的并集（做同样的数量裁剪）
  最终该文档的 answers 按 nodeId 去重（只含叶子，不存在祖先/后代冲突）
合并各候选文档的答案；按候选顺序 + 节点顺序截断到 TopKChapters；记录排名、reason、trace（调试日志）
```

- 结果结构（`QaSource`）：`rank / docId / nodeId / docTitle / docVersion / moduleName / sectionPath / locatorKind / locatorStart / locatorEnd / locatorText / text（父块全文）/ imageIds / reason`。`locatorText`：PDF 为“第 x 页”或“第 x–y 页”；Word 为“段落 a–b”（界面可以只显示章节）。
- 提取：通过启用的仓储（SQLite 优先，回退 JSON）取 `chunk_kind=parent` 的 `text` 和 `imageIds`；若父块缺失（索引不一致）则记录错误并按恢复流程重建，不用子块拼凑回答。
- 失败策略：LLM 连续失败/输出不可解析 → 先重试 1 次；仍失败则回退到**词面打分**（query token 对叶子节点的标题+摘要+sectionPath 计分，取最高分的叶子）并在日志/来源中标记 `degraded`。若词面也为零分 → 视为无命中，固定拒答。导航调用抛网络错误时，向 UI 发 `Error`（“知识库检索失败：…”）并结束本轮，不生成猜测答案。
- 成本边界：一次提问的导航调用上限 ≈ 1（文档路由）+ 候选文档数 × MaxNavigationDepth；默认 3 份 × 4 层较宽松，可在日志里统计实际调用数并按需调低。简单问题可被模型 `answerNodes` 提前结束（无需跑满深度）。

### 9.4 证据装配与无命中短路

- **装配**：按 `docId+nodeId` 去重（只含叶子，不存在祖先/后代同时命中的情况）、按导航排名排序；为每条分配从 1 开始的引用编号 `[n]`。如果合并后为空 → 无命中。
- **零命中（确定性拒答，适用于模式一/二；模式三见 §9.8.5）**：`KnowledgeQaRuntime.RetrieveAsync` 返回 `Sources.Count == 0` 时，`AgentService` **不调用 `RunStreamingAsync`、不调用任何工具、不消耗生成 token**，直接 `progress.Report(new AgentStreamEvent(AgentStreamEventKind.AssistantText, KnowledgeQaPrompts.NoEvidence))`。模式二在允许澄清且属于约束缺失场景时，可先走澄清分支而不是固定拒答（§9.8.4）。固定文案建议：
  > 未在当前知识库中检索到与这个问题相关的依据，已停止作答。请补充文档名称、章节名、错误码或更具体的操作对象后重试。
  若库中没有任何 ready 文档，在文案后附“当前知识库为空，请先在「设置 → 知识库问答 → 打开知识库」中导入文档。”
- **零命中的会话历史边界**：这一轮不调用 `RunStreamingAsync`，因此不经过 `ChatHistoryProvider`，`AgentSession` / `SessionJson` 中没有该问题与拒答。`MainViewModel` 仍把它作为普通用户消息 + 助手拒答消息保存到 `ConversationDocument.Messages`，重启后 UI 仍显示；但下一轮发给模型的历史里没有这一轮。要改变这一点需后续专门实现“无模型调用时手工写入 Agent 历史”，本期不做并以此语义写测试。`RecentTurns` 的检索缓冲在预检前更新，因此下一轮检索仍可利用上一轮零命中的用户问题（仅检索 query，不是模型历史）。
- **有证据但模型仍可能说不足**：内置 QA 指令要求“参考资料不足或互相矛盾时明确说明，不得猜测”。UI 始终展示实际检索来源卡片；即使模型正文没写 `[n]`，来源列表也是真实检索结果，评测时把“无依据断言”计入失败。
- **证据体量、超大叶子与预算**：默认 TopK=3、父块为整节全文。实施时按默认模型上下文设两个常量：`MaxParentChunkChars`（单个父块字符上限，建议 6,000–8,000）与 `MaxEvidenceChars`（单次注入总字符预算，建议约 12,000）。**入库切块阶段必须保证任何叶子父块 ≤ `MaxParentChunkChars`**：若某个叶子的原文超过上限，就把该叶子转为内部节点，并在其下按段落/步骤边界插入合成叶子子节点（标题如“原标题（续一）”，locator 取对应段落/页范围），直到每个合成叶子的父块都不超限；若单个段落本身就超限，按句/换行硬切成合成叶子并标记，不能截断数字、错误码、步骤 token。内部节点（含原超长叶子的整棵子树父块）只用于导航、永不注入。在线装配只接收导航选中的叶子父块，按排名整块加入，达到 `MaxEvidenceChars` 后跳过后续低排名命中，**绝不截断父块**；因为单个叶子父块 ≤ `MaxParentChunkChars` 且小于总预算（常量校验 `MaxParentChunkChars <= MaxEvidenceChars`），至少第一条命中一定能注入。导航提示继续提供 `charCount` 引导选具体节点。若坏数据导致没有任何完整父块可注入，按无命中固定拒答并记错误日志，不返回残章。两个常量先作为实现常量并记录日志，是否配置化在联调后决定。
- **可用性**：若检索很慢，UI 只显示“正在检索知识库…”，不显示模型答案；取消后回到空闲。

### 9.5 上下文注入（`TextSearchProvider`）

> 本节适用于模式一 `fixed_pipeline` 与模式二 `conversational` 的最终证据注入；模式三 `tool_calling` 不使用 `TextSearchProvider`，由模型调用知识库工具获得证据（§9.8.5）。

- `AgentFactory` 在模式一/二的 QA 分支用 `ChatClientAgentOptions` 构造 Agent，挂一个 `TextSearchProvider`；它的搜索委托不做第二次导航，只返回 `KnowledgeQaRuntime` 的本轮缓存结果（预检或编排已经决定证据）。`SearchTime = TextSearchProviderOptions.TextSearchBehavior.BeforeAIInvoke`。若 MAF 在同一次 `RunStreamingAsync` 内因工具循环多次触发（本设计无工具，正常一次），委托仍返回同一份缓存，不重复查库/重复花导航 token。
- 返回的 `TextSearchResult` 每条对应一个 `QaSource`：`Text` 是带编号头的父块全文（见下），`SourceName = $"{docTitle} · {sectionPath}"`，`SourceLink = $"knowledgeqa://{docId}/{nodeId}"`（仅作稳定标识，不必是可点击 URL；来源卡片由结构化数据生成）。
- 注入文本头建议：

```text
[资料 1] 《XX仪器操作手册》v3.2｜校准模块｜第三章 校准 > 3.2 零点校准｜第 18–20 页
<父块原文……>
```

Word 资料头的定位替换为“段落 a–b”。页面/资料编号与结构化 `QaSource.rank` 一致，模型被要求只引用这些编号。

- **会话历史必须过滤注入消息（1.29.0 实测，不可省略）**：`TextSearchProvider` 在 `BeforeAIInvoke` 注入的是一条 `user` 消息，默认 `InMemoryChatHistoryProvider` 会把它存进 `AgentSession`。用假 `IChatClient` + 1.29.0 程序集复现：`SerializeSessionAsync` 的 JSON 里 `stateBag.InMemoryChatHistoryProvider` 的消息含证据原文；连续两轮后同一份证据在会话 JSON 中出现多份，第二轮请求会再次发送上一轮证据。RackAgent 把 `SessionJson` 原样写入会话文件，所以**不配置过滤就等于把父块全文写进会话并让旧证据累积**，“临时注入”不能依赖默认行为。
- **落地方式**：QA 分支必须显式设置 `ChatClientAgentOptions.ChatHistoryProvider`，例如用 `InMemoryChatHistoryProvider` + `InMemoryChatHistoryProviderOptions` 的 `StorageInputRequestMessageFilter` / `StorageInputResponseMessageFilter`（1.29.0 提供）剔除 TextSearchProvider 注入的消息；识别依据用注入消息的 `AuthorName` / 来源标记（具体值在 P0 用真实对象打印后固化，不要只按文本前缀或“含 [资料”猜，普通用户也可能输入这些文字）。过滤后的存储只保留用户问题、助手回答及既有会话消息；过滤只作用于 storage，当前请求仍应带注入消息。证据仍不进入 `ConversationDocument.Messages` 的正文（其中只有结构化 `Sources` 元数据）。
- **验收**：单轮后 `SerializeSessionAsync` 不含父块/注入文本；连续两轮时第二次请求发给 fake client 的上下文只含当前一份证据、不含上一轮证据；`SessionJson` 不含图片字节。若改用自定义 `ChatHistoryProvider`，同样以这三条为门槛并回归 P0。`TextSearchProvider` 自身可能在会话状态里保存少量 `StateKeys` 等状态，这不等于证据全文，但同样用“SessionJson 不含证据原文”验收。
- 缓存生命周期：`SetEvidence(sources)` 在 `RunStreamingAsync` 前，`ClearEvidence()` 在 `finally`；切换会话/重建 Agent 时运行时对象重新创建；`AgentService` 为单次运行模型（`_isRunning`），不存在并发两轮共用缓存。

### 9.6 生成与拒答

- **内置 QA 指令**（`KnowledgeQaPrompts.Instructions`，固定、不随用户 `SystemPrompt` 改变）至少包含：

```text
你是仪器操作知识库问答助手。必须遵守：
1. 只能使用本轮提供的【参考资料】回答，不得用模型自身知识补充参数、步骤、错误码含义或数值。
2. 每个结论句后标注对应资料编号，如 [1]；多个来源用 [1][2]。没有依据时不要编造编号。
3. 操作步骤必须按文档原文顺序完整给出，保留菜单名、数值、单位、错误码和章节号，不得省略关键步骤。
4. 参考资料不足以回答、或彼此矛盾时，明确回答“文档中没有找到足够依据”并说明缺少什么；不要猜测。
5. 仅依据资料中的文字（含图片描述）。不要声称看到了未提供的截图细节。
```

- **不挂载工具**：QA 模式甚至不挂载时间/数学/文件工具，避免工具输出成为“证据”；`AgentFactory` 中 QA 分支不收集 `_toolRegistry` 的工具。工具集设置保留在设置里供普通模式用。
- **采样**：沿用 `AgentService.ApplySettingsAsync` 已构造的 `_runOptions`（先 `ModelCapabilities.Build`）；`Temperature` 由用户在「通用」设置中调整（建议知识库问答场景调低，但设计不硬编码）。`ModelCapabilities` 自动去掉推理模型不支持的 temperature；QA 不应绕过它。
- **输入**：传给 `RunStreamingAsync` 的仍是本轮原始用户输入（会话历史由 `AgentSession` 维护），证据上下文只通过 Provider 注入；不要把带证据的拼接文本直接写进用户消息。
- **拒答文字**：模型没找到依据时的拒答由指令约束；零命中则是 §9.4 的固定文案。两类都不应出现具体参数/步骤猜测。

### 9.7 引用、截图与会话持久化

**数据形状**（建议；放宿主 `Models/KnowledgeQaSource.cs`，可序列化）：

```csharp
public sealed class KnowledgeQaSource
{
    public int Rank { get; set; }
    public string DocId { get; set; } = string.Empty;
    public string NodeId { get; set; } = string.Empty;
    public string DocTitle { get; set; } = string.Empty;
    public string? DocVersion { get; set; }
    public string? ModuleName { get; set; }
    public string SectionPath { get; set; } = string.Empty;
    public string LocatorKind { get; set; } = "page";      // page | paragraph
    public int LocatorStart { get; set; }
    public int LocatorEnd { get; set; }
    public List<string> ImagePaths { get; set; } = new();  // 相对 knowledge 根
}
```

**流转**：

1. `AgentStreamEventKind` 增加 `QaSources`；`AgentStreamEvent` 记录追加可选参数 `IReadOnlyList<KnowledgeQaSource>? Sources = null`（保留原三参数位置，旧调用 `new AgentStreamEvent(kind, text, toolName)` 不受影响）。
2. 流结束后、`SendAsync` 返回前发 `new AgentStreamEvent(AgentStreamEventKind.QaSources, string.Empty, Sources: sources)`。`MainViewModel.SendAsync` 的 `Progress` 回调处理该 kind：挂到当前助手 `ChatMessageViewModel.Sources`（若尚未创建助手消息则创建空消息）并刷新 UI。
3. `ChatMessageViewModel` 增 `Sources` 可观察属性（列表）；`MainWindow.xaml` 在助手气泡内 `MarkdownView` 下方增加 `ItemsControl`（仅 `Sources.Count>0` 可见）。
4. `PersistedMessage` 追加 `public List<KnowledgeQaSource>? Sources { get; set; }`，用 `[JsonIgnore(Condition = WhenWritingNull)]` 保持旧会话文件体积/形状不变；`ConversationDocument.Version` 可升为 2（现有代码不校验 Version，旧文件照读）。`MainViewModel.BuildDocument` 复制 `message.Sources`，`ReplaceMessages` 还原。
5. `QaSource` 是检索层内部结构（含父块全文 `Text` 与 `ImageIds`）；`KnowledgeQaSource` 是脱离全文、可持久化的展示快照，由前者映射（`Rank` 保留，`ImageIds` 解析成相对 `knowledge` 根的 `ImagePaths`，`Reason` 等仅诊断字段不持久化）。只持久化元数据（文档/节点/章节/定位符/相对图片路径），**不持久化父块全文**；来源卡片可以展示已保存的标题/章节/定位符和缩略图。旧会话（无 Sources）照常显示，没有来源区域。
6. 截图：`ImagePaths` 解析为 `knowledge` 根的绝对路径；UI 用 `BitmapImage` 的 `CacheOption=OnLoad`（或等价加载方式）加载缩略图，避免文件锁；默认折叠，展开来源卡片再懒加载，限制每份来源的缩略图数量（如最多 4 张，更多给“查看全部”）。文件不存在（文档被删/移走）显示占位“原图已不可用”，不影响会话打开。点击可打开原图（若存在）。
7. 引用编号 `[n]` 与 `KnowledgeQaSource.Rank` 一一对应；来源卡片按 Rank 排序。即使模型正文漏标/错标，来源列表仍展示真实检索结果；评测对错标计分。模式三可能在一轮内多次调用知识库工具，编号由本轮 `EvidenceLedger` 统一分配，来源事件按增量快照发出，见 §9.8.5。
8. 取消/失败时：若尚未产生助手正文则没有 QaSources；已有部分文本时可选择不挂来源（本期简单：只在成功完成流后发 QaSources，取消轮次不展示截图，避免半截回答）。下一次提问重新检索。模式三在工具调用阶段已获得来源但用户取消生成时，是否保留已获得的来源卡片需按 §9.8.5 的约定处理（默认可展示已实际检索到的来源，取消只在正文未产生时收敛）。

### 9.8 知识库应用模式（三种 Strategy 实现）

#### 9.8.1 目标与边界

启用知识库（`KnowledgeQa.Enabled=true`）时，通过 `KnowledgeQa.ApplicationMode` 选择知识库应用模式。三种模式共享入库、存储、检索器、树导航、Tokenizer、父/子块、图片元数据、来源模型与事件模型；差异集中在四件事：

1. 如何构造 QA Agent（提示词、工具、上下文提供者、历史提供者）；
2. 一轮对话如何决定是否检索、何时检索、检索几次；
3. 证据如何注入或通过工具返回，以及零命中/澄清如何处理；
4. 会话状态、模型历史与来源如何持久化。

模式是应用级配置，切换后沿用现有 `ExportSession → 重建 Agent → RestoreSession` 流程。普通模式（`Enabled=false`）完全不进入本节的模式选择。

| 模式 ID | 名称 | 定位 | 默认 |
|---|---|---|---|
| `fixed_pipeline` | 固定流水线（当前实现） | 保留现有单次预检 → 零命中固定拒答 → `TextSearchProvider` 注入 → 生成，行为零回归 | 是 |
| `conversational` | 多轮编排 | 对话状态 + 查询理解/重写 + 上一轮证据复用 + 有界补充检索 + 澄清；不挂载通用工具 | 否 |
| `tool_calling` | 通用工具调用 | 通用 Agent 工具循环：挂载已启用通用工具，并把知识库查询作为一个只读 `AITool` 交给模型自主调用 | 否 |

约定：

- 模式 ID 稳定、小写、可序列化，配置非法时中文报错且不静默回退。
- 模式一/二仍然遵守“QA 模式不挂载通用工具、不使用用户 `SystemPrompt`、只基于证据作答”的约束；模式三是显式选择的通用工具调用模式，允许模型使用通用工具和自身知识，不承诺“无证据必拒答”，UI/设置页必须明确提示这一差异。
- 共享检索栈修复（只允许叶子节点作为证据、内部节点只导航、证据预算多样化、父块不截断、图片/来源字段一致）对三种模式同时生效，不因模式不同复制一套检索实现。

#### 9.8.2 设计模式与代码骨架

采用 **Strategy（策略）+ Factory/Registry（工厂/注册表）+ Template Method/共享 Helper（公共模板/辅助）**：

- 每个模式是 `IKnowledgeQaMode` 的一个独立实现，封装该模式的 Agent 构造和单轮执行逻辑；不在 `AgentService`/`AgentFactory` 中写 `switch (mode)` 堆叠业务分支。
- `KnowledgeQaModeRegistry` 根据配置的 `ApplicationMode` 解析实现；未注册或非法 ID 在创建 Agent 前抛中文配置错误。
- `KnowledgeQaModeBase` 提供公共能力：事件上报、来源转展示模型、证据格式化、`TextSearchProvider`/历史提供者构造、流式运行封装、错误映射、`EvidenceLedger` 管理等；具体模式只实现差异步骤。
- **Agent 构造也属于策略的一部分**：模式一/二需要不挂工具 + QA 指令 + 注入提供者 + 过滤式历史提供者；模式三需要通用工具 + 知识库工具 + 用户提示词 + 普通历史。因此接口同时包含构建与执行两个职责，而不是只在 `SendAsync` 后分流。

```csharp
public interface IKnowledgeQaMode
{
    string Id { get; }

    Task<AgentRuntime> CreateRuntimeAsync(
        KnowledgeQaModeBuildContext context,
        CancellationToken cancellationToken);

    Task<KnowledgeQaTurnResult> ExecuteTurnAsync(
        KnowledgeQaTurnContext context,
        IProgress<AgentStreamEvent> progress,
        CancellationToken cancellationToken);
}

public sealed class KnowledgeQaModeBuildContext
{
    public required AppSettings Settings { get; init; }
    public required KnowledgeQaOptions Options { get; init; }
    public required IChatClient GenerationClient { get; init; }
    public required IChatClient RetrievalClient { get; init; }
    public required KnowledgeQaRuntime QaRuntime { get; init; }
    public required IToolSetRegistry ToolRegistry { get; init; }
    public required IToolConfirmationService Confirmation { get; init; }
}

public sealed class KnowledgeQaTurnContext
{
    public required KnowledgeQaRuntime Qa { get; init; }
    public required AgentRuntime Runtime { get; init; }
    public required AppSettings Settings { get; init; }
    public required KnowledgeQaOptions Options { get; init; }
    public required string Input { get; init; }
    public required ChatClientAgentRunOptions RunOptions { get; init; }
    public required IChatClient GenerationClient { get; init; }
    public required IChatClient RetrievalClient { get; init; }
    public required ConversationSessionState SessionState { get; init; } // 宿主侧会话状态/持久化访问
}

public sealed record KnowledgeQaTurnResult(
    KnowledgeQaTurnOutcome Outcome,          // Answered / NoEvidence / Clarified / Cancelled
    IReadOnlyList<QaSource> Sources,
    bool Degraded);
```

集成方式：

- `AgentFactory.CreateAsync` 在 `settings.KnowledgeQa.Enabled=true` 时：创建共享 `KnowledgeQaRuntime` 与生成/导航/可选 caption 客户端，读取 `KnowledgeQaModeRegistry`，调用选中模式的 `CreateRuntimeAsync` 得到 `AgentRuntime`；`AgentRuntime` 持有模式实例（或模式 ID），不持有模式判断布尔值。
- `AgentService.SendAsync` 检测到 `runtime.KnowledgeQa is not null` 时，把控制权交给 `runtime.KnowledgeQaMode.ExecuteTurnAsync`；`AgentService` 仍负责 `_isRunning`、调试记录、取消、通用异常兜底与结束清理，不关心模式内部流程。
- `KnowledgeQaModeRegistry` 在 DI 中注册三种实现的单例/工厂；模式实现本身不持有单轮可变状态，单轮证据/缓存放在 `KnowledgeQaTurnContext` 或 `KnowledgeQaRuntime` 的每轮作用域中，避免并发串扰（当前单实例单轮运行，但接口按此约束设计）。
- 现有 `StreamAgentUpdatesAsync`、`QaQueryBuilder`、`KnowledgeQaRetriever`、`TreeNavigator`、`KnowledgeQaPrompts` 等作为共享能力复用；`QaQueryBuilder` 仅模式一直接使用，模式二由 `QaQueryPlanner` 扩展，模式三不使用预检注入。

#### 9.8.3 模式一：`fixed_pipeline`（当前行为基线）

- **Agent**：QA 内置指令，不挂载任何通用工具，`TextSearchProvider(BeforeAIInvoke)` 注入本轮证据，过滤式 `InMemoryChatHistoryProvider` 过滤注入消息。
- **单轮流程**：`QaQueryBuilder.Build(input, recentUserInputs, RecentTurns)` → 单次 `RetrieveAsync` → 零命中不调用生成模型并返回固定拒答（不进入 `AgentSession`，仅保存到会话文档/UI，见 §9.4）→ 有命中时发送 `QaSources` → `SetEvidence` → `RunStreamingAsync` → `ClearEvidence`。
- **保留范围**：保持现有交互、提示词、工具为空、零命中与历史过滤语义，作为升级后的回归基线；不因为引入模式框架改变默认行为。
- **适用场景**：单轮明确问题、低成本/低延迟优先、需要确定性“无证据拒答”的严格场景。

#### 9.8.4 模式二：`conversational`（多轮编排）

**目标**：在不放松证据约束、不挂载通用工具的前提下，支持多轮会话的指代消解、连续追问、步骤续写、跨章节/跨文档比较、必要澄清和“发现不够时再查一次”。

**Agent 构造**：与模式一相同的 QA 指令（追加多轮边界规则）+ 无通用工具 + `TextSearchProvider` 注入本轮合并后的证据 + 过滤式历史提供者；`AgentService` 传入原始用户输入，重写查询只用于检索。

**1）会话级 QA 状态**

在会话文档中持久化轻量状态（只存元数据，不存父块正文）：

```csharp
public sealed class ConversationQaState
{
    public string? ActiveTopic { get; set; }
    public List<string> ActiveDocIds { get; set; } = new();
    public string? ActiveModule { get; set; }
    public string? ActiveVersion { get; set; }
    public List<EvidenceRef> RecentEvidenceRefs { get; set; } = new();
    public string? PendingClarification { get; set; }
    public KnowledgeQaTurnOutcome LastOutcome { get; set; }
}

public sealed class EvidenceRef
{
    public string DocId { get; set; } = string.Empty;
    public string NodeId { get; set; } = string.Empty;
    public int LastUsedTurn { get; set; }
}
```

- 旧会话无该字段时按空状态处理，不报错。
- `ActiveDocIds` 默认作为候选排序的**软偏好**；只有用户明确说“这份文档/这个版本/只看……”时才作为硬约束。
- 主题切换（用户提出明显新问题、提到其他文档/产品/模块）时清空旧活动文档和旧证据引用；比较类意图允许同时保留多个活动文档。

**2）查询理解与重写**

`QaQueryPlanner` 使用知识库读取模型（`RetrievalModel`，未配置则默认模型）输出严格 JSON；解析失败或超时回退到确定性的 `QaQueryBuilder` 拼接，不阻断提问。输入包括：当前输入、最近 `ConversationHistoryTurns` 轮用户/助手消息、`ConversationQaState`、上一轮结果类型。输出示例：

```json
{
  "resolvedQuery": "TotalChrom 安装 Part 2 Load the TotalChrom Software 的具体步骤",
  "intent": "follow_up",
  "needsRetrieval": true,
  "reusePreviousEvidence": false,
  "constraints": {
    "docId": "dddaa411...",
    "module": null,
    "version": null,
    "sectionPath": "Part 2"
  },
  "topicShift": false,
  "clarificationQuestion": null
}
```

意图至少区分：`new_question`、`follow_up`、`compare`、`document_lookup`、`meta`（切换文档/模块/重置主题）、`clarify`、`out_of_scope`。约束包括：文档 ID/标题、模块、版本、章节路径、错误码/参数名等。低延迟优化：会话无历史且输入不含明显指代时，可直接使用原始输入并跳过规划调用；含“它/这个/第二步/刚才/另一份”或多轮历史时启用重写。

**3）一轮执行流程**

```text
用户输入
  → 读取 ConversationQaState + 最近历史
  → QueryPlanner（重写查询、识别意图/约束/主题切换）
  → 是否需检索 / 是否复用旧证据 / 是否需要澄清
  → 初始检索（若需要）
  → 证据充分性评估 + 有界补充检索（0..MaxSupplementalRetrievalRounds）
  → 合并/去重证据，更新 EvidenceLedger 与 ConversationQaState
  → 若仍无证据：确定性拒答（或已有明确澄清场景则返回澄清）
  → TextSearchProvider 注入合并证据
  → RunStreamingAsync（原始输入 + 会话历史）
  → QaSources 事件 + 持久化状态/来源引用
```

**4）上一轮证据复用**

- 当意图为 `follow_up` 且当前问题明显指向上一轮内容时，先从 `RecentEvidenceRefs` 按 `docId/nodeId` 从 JSON/SQLite 仓储重新读取父块并加入本轮证据；不为全文写入会话。
- 文档/节点仍存在则复用并参与当前轮编号；已被删除/禁用/归档则标记不可用，必要时重新检索。
- 证据引用只保留最近 1–2 轮（或按配置/主题切换清理），避免无限累积；`ConversationHistoryTurns` 控制用于理解的文本历史，不保存证据全文。

**5）有界补充检索循环**

- 默认最多 `MaxSupplementalRetrievalRounds=1`（范围 0–3）。每一轮由评估器根据问题、会话上下文和当前已得证据的目录级摘要/标题，输出：

```json
{
  "sufficient": false,
  "missing": "缺少 Part 2 的具体安装步骤",
  "supplementaryQueries": ["TotalChrom Part 2 Load the TotalChrom Software 安装步骤"],
  "targetDocId": "dddaa411..."
}
```

- 补充检索调用同一个 `KnowledgeQaRetriever`，支持查询、目标文档、目标节点、排除已得节点、模块/文档约束与证据预算；仍走 BM25 初筛 + 树导航，仍只返回叶子父块。
- 停止条件：评估为足够、没有新增有效节点、达到最大补充轮数、达到调用/字符预算、用户取消。补充检索的中间过程只向 UI 发 `Status`（如“正在补充检索…”），不向用户流式输出中间答案。
- 若评估仍不足且存在可消歧信息缺失（如多个版本/文档歧义），且 `EnableClarification=true`，返回结构化澄清问题；否则按内置指令说明依据不足或走无命中拒答。

**6）证据装配与预算**

- 合并来源：本轮新检索 + 复用旧证据 + 补充检索，按 `docId+nodeId` 去重；排序优先级建议为：本轮补充/初始高排名命中、上一轮复用证据、其余。
- 多样性保底：多个候选文档时，为高排名候选文档保留最低配额，避免一个文档的父块先占满 `MaxEvidenceChars` 导致后续文档全部被跳过；但总量仍受 `TopKChapters` 与 `MaxEvidenceChars` 限制。
- 仍整块保留叶子父块，不截断；单个叶子父块超过预算时跳过并记录日志；坏数据导致无完整父块时按无命中处理。
- 每轮重新分配 `[1]..[n]` 给本轮合并证据，内部以稳定 `docId/nodeId` 保留映射；复用的旧来源同样生成来源卡片，并可标记“沿用上一轮资料”。

**7）历史、零命中与澄清**

- 模式二要求宿主可控历史：正常问答、零命中固定拒答、澄清提问、文档列表回答都作为普通用户/助手消息进入模型历史；只过滤 `TextSearchProvider` 注入的证据消息，证据全文仍不进入 `SessionJson`。
- 零命中轮次虽然不调用生成模型，仍把“问题 + 固定拒答”追加到宿主历史并记录 `LastOutcome=NoEvidence`；澄清轮次记录 `LastOutcome=Clarified` 与 `PendingClarification`，下一轮用户回答可继续该澄清。
- 用户取消轮次按现有语义处理，不写入虚假完整回答；状态记录为 `Cancelled`，不把半截答案当成依据。
- 生成指令追加多轮边界：历史仅用于理解指代与延续任务，事实性结论必须来自本轮参考资料；不得凭上一轮回答记忆补造缺失细节。

**8）模式二诊断/调试**

调试记录增加：模式 ID、重写前后查询、意图/约束、是否复用旧证据、补充检索轮次与每次查询、评估结果、最终证据与零命中/澄清原因；不把 API Key 或完整证据重复写入日志。UI 状态可从“正在理解问题 → 正在检索知识库 → 正在补充检索 → 正在生成回答”按阶段推进。

#### 9.8.5 模式三：`tool_calling`（通用工具调用，知识库查询作为一个工具）

**目标**：把知识库查询作为通用 Agent 的一个只读工具，由模型根据问题和工具结果自主决定是否调用、调用几次；同时保留已有通用工具集、确认机制、会话与调试能力。该模式是“通用工具调用”语义，不等同于模式一/二的严格证据拒答模式。

**Agent 构造**：

- 指令：使用 `AppSettings.SystemPrompt`（为空时使用既有默认/内置系统提示），再追加固定 `KnowledgeQaPrompts.ToolCallingGuidance`，说明：涉及本地知识库文档时优先调用 `knowledge_query`；使用其返回资料时按返回编号 `[n]` 引用；工具无结果时不要编造；通用工具按现有确认规则使用。
- 工具：按现有 `ToolSetRegistry` 挂载已启用且 `Loaded` 的工具集（继承 `ConfirmingAIFunction` 规则），并**额外**挂载一个只读知识库查询 `AITool`。通用工具与知识库工具是**并存关系，不是二选一**：现有工具集的启用状态、确认开关和设置页「工具」Tab 的配置保持不变；知识库工具由宿主直接创建，不进入 `ToolSetRegistry` / `ToolSetDefaults`，不改变工具集配置；即使所有通用工具都禁用，只要 `tool_calling` 模式启用，`knowledge_query` 仍挂载。知识库工具默认不需要用户确认（只读；如需策略可配置），通用工具仍按各自 `RequireConfirmation` 执行确认，确认流程沿用现有 `ConfirmingAIFunction`。
- 上下文提供者：不使用 `TextSearchProvider` 与 QA 严格注入；走通用工具调用循环。会话历史使用普通 Agent 历史；通用工具与知识库工具调用结果由 MAF 处理。

**知识库工具契约**（单一工具，名称以 `KnowledgeQaPrompts`/常量冻结）：

```text
name: knowledge_query
description: 查询本地知识库文档，返回带引用编号的原文证据、来源元数据（文档/章节/页码或段落）与可引用图片。
parameters:
  query: string（必填，检索问题/关键词/错误码）
  docId?: string（可选，限定文档）
  module?: string（可选，模块过滤，仍受配置 ModuleFilter 约束）
  topK?: integer（可选，1..5，默认 TopKChapters）
```

- 实现：工具委托校验参数、裁剪上限，复用 `IKnowledgeQaRetriever`/仓储，必要时扩展 `RetrievalRequest` 支持文档/模块/节点约束；返回格式化文本证据（与 §9.5 注入资料头类似，含 `[资料 n]`、文档、章节、定位、父块原文、可引用图片列表）以及宿主侧结构化 `QaSource` 元数据。
- 知识库工具仍遵守安全边界：只读、只访问知识库当前 `ready && isActive && isEnabled` 文档；`ModuleFilter` 是配置级硬过滤；查询 token 走 tokenizer，不把用户原文拼入 FTS `MATCH`；不回传服务器路径/密钥。
- 模型若多次调用，允许用不同 query/docId/topK 继续查；超过 `MaxKnowledgeToolCalls` 后工具返回“已达到本轮知识库查询次数上限，请基于现有结果回答或说明不足”，并记住不再执行额外检索；总工具循环也应有上限（如 `MaxToolCallRounds`）防止异常模型死循环。取消信号传给工具内部检索/导航调用。

**证据账本与引用编号**：

- 每次用户轮次创建 `EvidenceLedger`：以 `docId+nodeId` 为键，按首次返回顺序分配全局 `[资料 n]`；重复命中的节点复用同一编号，不重复注入。
- 每次 `knowledge_query` 返回该次新增/命中的资料编号与文本；同一轮多次工具调用共享账本。`topK`/`MaxEvidenceChars` 上限按总账本控制，避免多轮工具调用无限膨胀。
- `QaSources` 事件在模式三中按**增量快照**发送：每完成一次知识库工具调用后发送当前账本全量来源（或至少新增来源的增量事件，UI 以 `docId/nodeId` 去重合并）；最终生成完成/取消再按约定收敛。`Rank` 与账本编号一致，`MainViewModel` 需支持更新当前助手消息的来源列表。
- 来源卡片、图片解析、会话持久化沿用 §9.7 的 `KnowledgeQaSource` 元数据链路；若模型未引用某条工具返回证据，来源列表仍展示本轮实际检索到的资料，评测时可统计“检索到但未引用”的比例。

**零命中/工具失败**：

- 知识库工具无命中时返回明确文本（例如“知识库未检索到相关依据……”）作为工具结果，不抛出 UI 错误；模型可在次数上限内改写查询重试，或基于通用工具/自身知识继续回答。
- 检索异常/导航异常转为工具可读错误结果（或按现有 Agent 错误事件策略），不伪造证据；记录调试状态，便于区分“无命中”“检索失败”“模型未调用工具”。
- 不执行模式一/二的固定拒答短路；是否提示“知识库无依据”由模型按工具指引与系统提示决定。为避免误导，模式三的 UI 状态/设置页必须提示“该模式允许模型使用通用工具与模型知识，证据约束弱于固定流水线/多轮编排”。

**历史持久化与证据不落盘**：

- 通用 Agent 的会话历史可能包含工具调用/工具结果消息。知识库工具返回的父块全文不得长期写入 `SessionJson`：通过自定义 `ChatHistoryProvider` / 存储过滤器（在 P0 用真实 1.29.0 对象验证 tool call 与 tool result 的关联字段）在**存储输入/输出响应消息**时，把知识库工具结果替换为紧凑占位（如工具名 + 命中的 `docId/nodeId` 列表 + “已省略证据全文”），保留当前请求内的完整工具结果供模型推理；或等价地在会话导出前脱敏并在恢复时按引用重建。
- 普通通用工具的结果按现有普通模式语义保存；`ConversationDocument.Messages` 仍只持久化用户/助手消息与结构化 `Sources`，不存父块全文/图片字节。
- 模型可在下一轮再次调用 `knowledge_query` 检索旧内容，不依赖会话中保存的证据全文。

#### 9.8.6 三种模式共享能力与差异矩阵

| 能力/行为 | `fixed_pipeline` | `conversational` | `tool_calling` |
|---|---|---|---|
| Agent instructions | 内置 QA 指令 | 内置 QA 指令 + 多轮边界 | 用户 `SystemPrompt` + 知识库工具指引 |
| 通用工具 | 不挂载 | 不挂载 | 按已启用 `ToolSetRegistry` 挂载 + 确认包装 |
| 知识库工具 | 无 | 无 | `knowledge_query` 只读 `AITool` |
| 检索触发 | 每轮一次预检 | 查询理解后初始检索 + 有界补充检索 | 模型按需调用，0..N 次（有上限） |
| 证据注入 | `TextSearchProvider` | `TextSearchProvider`（合并证据） | 工具结果返回，账本收集，无注入 Provider |
| 多轮会话状态 | 无（仅 `RecentTurns` 输入拼接） | `ConversationQaState` + `EvidenceRef` | 普通 Agent 历史（知识库结果脱敏） |
| 上一轮证据复用 | 否 | 是（按引用恢复） | 模型再次调用工具（或宿主缓存可选，非必须） |
| 零命中 | 固定拒答、不调用生成 | 固定拒答或澄清（按配置/场景） | 工具返回无命中，模型决定重试/回答 |
| 来源卡片 | `QaSources` 流前发送 | `QaSources` 流前发送（合并/复用来源） | `QaSources` 按工具调用增量更新 |
| 证据全文持久化 | 不写入会话 | 不写入会话 | 知识库工具结果存储前脱敏为引用 |
| 证据约束强度 | 强（仅证据） | 强（仅证据 + 多轮理解） | 弱（通用工具/模型知识可用，引导优先用知识库） |

共享基础规则对三者一致：JSON 为事实源、SQLite/BM25 派生、只保留叶子父块作为证据、内部节点只导航、父块不截断、BM25 安全查询、图片/来源元数据模型、`AppSettings.Clone`/设置保存闭环、`ModelCapabilities` 采样参数收敛。

#### 9.8.7 会话状态、持久化与模式切换

- `ConversationDocument` 增加可选 `QaState`（`ConversationQaState`，camelCase，旧会话缺省为空）；`PersistedMessage.Sources` 继续保存来源元数据。模式一只需现有字段；模式二同时保存 `QaState`；模式三主要使用消息与普通 Agent 会话。
- 模式切换（保存设置或重建 Agent）沿用 §3.4/§10.3 的 `ExportSession → 重建 → RestoreSession`：UI 会话消息始终保留；若目标模式的 Agent 会话格式/工具历史不兼容导致 `DeserializeSessionAsync` 失败，降级为新会话并继续显示 UI 消息，不丢用户可见对话；模式二的 `QaState` 保留，下一轮可基于它重建检索上下文（必要时清空活动文档与证据引用，避免跨模式误用）。
- 模式一/二的历史过滤：只过滤 `TextSearchProvider` 注入消息；模式二零命中/澄清轮次按 §9.8.4 进入普通历史，模式一保持 §9.4 现有语义。
- 模式三的工具历史脱敏必须在 `SerializeSessionAsync`/持久化路径上验证 `SessionJson` 不含父块全文；图片仍只存元数据/路径。

#### 9.8.8 UI、配置与调试

- `SettingsWindow → 知识库问答` Tab 增加“应用模式”下拉框（三项及一句话说明：当前固定流水线/多轮编排/通用工具调用），并随模式显示相关参数（或标注高级参数在 `settings.json` 配置）；保存时先校验 `ApplicationMode` 与所有范围，再走现有保存/重建闭环。
- 主窗口 QA 徽标显示当前模式，如“知识库问答 · 固定流水线”“知识库问答 · 多轮编排”“知识库问答 · 通用工具调用”；模式三可显示知识库工具调用状态（沿用 ToolCall/ToolResult 事件）。
- 模式三来源卡片需要支持增量更新/合并；模式二状态栏按阶段更新；来源卡片仍按 `Rank` 展示，旧会话无 `Sources` 照常打开。
- 调试轨迹记录 `ApplicationMode`、模式二查询计划/补充检索/澄清/证据复用、模式三工具调用列表与知识库工具命中来源，便于按模式回归和对比调用成本；日志不记录密钥。

#### 9.8.9 验收门槛（详见 §14.5）

- 模式一：现有全部测试与基线行为不回归；默认配置未显式设置 `ApplicationMode` 时仍为 `fixed_pipeline`。
- 模式二：多轮追问（“第二步呢”“这个错误码怎么办”）检索重写命中；零命中/澄清进入历史且证据全文不进入 `SessionJson`；无证据时仍不调用生成或返回澄清；证据复用不依赖会话保存正文。
- 模式三：启用通用工具 + 知识库工具时可调用 `knowledge_query`；多次调用来源编号去重/连续；工具结果正文不出现在 `SessionJson`；零命中工具结果可被模型处理；工具调用次数上限生效。
- 模式校验与设置保存：非法 `ApplicationMode` 不落盘、不静默回退；保存其他设置不丢模式及模式字段；旧 `settings.json` 无该字段时继承默认 `fixed_pipeline`。

---

## 10. 关键实现设计

### 10.1 新增模块与文件落点

```text
RackAgent.sln
├─ RackAgent.KnowledgeQa\                       # 新增类库，TargetFramework net10.0
│    Parsing\      DocxParser.cs / PdfParser.cs / TextLayerDetector.cs / ScannedPdfException.cs
│    Ingestion\    KnowledgeQaIngestor.cs / ImageExtractor.cs / ImageCaptioner.cs / TreeBuilder.cs / Chunker.cs
│    Storage\      FileJsonStorageLayer.cs / SqliteStorageLayer.cs / SqliteBm25StorageLayer.cs / KnowledgeQaCatalog.cs
│    Retrieval\    KnowledgeQaRetriever.cs / TreeNavigator.cs / QaQueryBuilder.cs / KnowledgeQaTokenizer.cs
│    Modes\        IKnowledgeQaMode.cs / KnowledgeQaModeBase.cs / KnowledgeQaModeRegistry.cs
│                  FixedPipelineQaMode.cs / ConversationalQaMode.cs / ToolCallingQaMode.cs
│    Modes\Conversational\  QaQueryPlanner.cs / ConversationQaState.cs / EvidenceRef.cs
│    Modes\Tools\   KnowledgeQueryTool.cs / EvidenceLedger.cs / QaToolHistorySanitizer.cs
│    Prompts\      KnowledgeQaPrompts.cs / TreePrompts.cs / CaptionPrompts.cs
├─ RackAgent\                                # 既有宿主（net10.0-windows）
│    Models\KnowledgeQaOptions.cs / KnowledgeQaSource.cs / AgentStreamEvent.cs / AppSettings.cs / ConversationSnapshot.cs
│    Services\AgentFactory.cs / AgentService.cs / SettingsStore.cs / KnowledgeQaRuntime.cs（或放内核）
│    ViewModels\MainViewModel.cs / SettingsViewModel.cs / KnowledgeLibraryViewModel.cs
│    Views\KnowledgeLibraryWindow.xaml(.cs) / SettingsWindow.xaml / MainWindow.xaml
│    appsettings.json
└─ RackAgent.Tests\（可选，建议新增）            # xUnit 或现有验证方式；解析/存储/检索夹具
```

- `RackAgent.KnowledgeQa` **不是**工具集程序集：不实现 `IToolProvider`、不进入 `ToolSetDefaults`、不被 `ToolSetLoader` 扫描或 `ToolSetRegistry` 挂载；它由宿主 `ProjectReference` 直接引用，可独立做单元测试（不依赖 WPF）。
- 新 NuGet 包：`PdfPig`、`DocumentFormat.OpenXml`、`Microsoft.Data.Sqlite`；可选 `Docnet.Core`；测试项目按需 `xunit` 等。M.E.AI / MAF 引用沿用宿主版本，避免类型标识不一致（与 `RackAgent.Abstractions` 现有约束一致）。

### 10.2 核心接口

```csharp
namespace RackAgent.KnowledgeQa;

public sealed record KnowledgeQaImportRequest(
    string SourcePath, string Title, string? ModuleName, string? DocType,
    string Version, bool ReplaceExistingVersion = false);

public interface IKnowledgeQaIngestor
{
    Task<KnowledgeQaDocumentInfo> ImportAsync(
        KnowledgeQaImportRequest request,
        IProgress<KnowledgeQaIngestProgress>? progress,
        CancellationToken ct = default);
}

public interface IKnowledgeQaLibrary
{
    IReadOnlyList<KnowledgeQaDocumentInfo> List();
    Task DeleteAsync(string docId, CancellationToken ct = default);
    Task ReindexAsync(CancellationToken ct = default);   // 从 JSON 重建当前启用的派生层
}

public sealed record QaSource(
    int Rank, string DocId, string NodeId, string DocTitle, string? DocVersion,
    string? ModuleName, string SectionPath,
    string LocatorKind, int LocatorStart, int LocatorEnd,
    string Text, IReadOnlyList<string> ImageIds, string? Reason);

public sealed record KnowledgeQaRetrieval(IReadOnlyList<QaSource> Sources, bool Degraded = false);

public interface IKnowledgeQaRetriever
{
    Task<KnowledgeQaRetrieval> RetrieveAsync(string query, CancellationToken ct = default);
}

public interface IStorageLayer
{
    string Name { get; }
    Task WriteAsync(DocumentBundle bundle, CancellationToken ct = default);
    Task DeleteAsync(string docId, CancellationToken ct = default);
    Task RebuildAsync(IEnumerable<DocumentBundle> bundles, CancellationToken ct = default);
}
```

`DocumentBundle` 是 `Info + Tree + Chunks + Images + SourceFile` 的聚合。`StoragePipeline` 构造时按 `StorageType` 组装：`json` → `[FileJson]`；`sqlite` → `[FileJson, Sqlite]`；`sqlite_bm25` → `[FileJson, Sqlite, SqliteBm25]`。`SqliteBm25` 的写入/重建不能独立于前两层（组合工厂只从 `StorageType` 生成，所以天然满足依赖）。`IStorageLayer` 提供 `RebuildAsync` 与启动校验（见 §5.6），不提供独立的 `ValidateAsync`。

知识库应用模式的契约与工厂见 §9.8.2：`IKnowledgeQaMode`、`KnowledgeQaModeBuildContext`、`KnowledgeQaTurnContext`、`KnowledgeQaTurnResult`、`KnowledgeQaModeRegistry`。`IKnowledgeQaRetriever` 需要扩展可选的 `RetrievalRequest`（查询、文档/模块约束、目标节点、排除节点、TopK、预算），三个模式共用同一实现；模式二/三的规划与账本能力分别放在 `Modes\Conversational` 与 `Modes\Tools`，不污染存储层。

### 10.3 `AgentFactory` 与 `TextSearchProvider`（按当前 1.29.0 真实 API）

当前：

```csharp
var agent = chatClient.AsAIAgent(
    name: "RackAgent",
    instructions: settings.SystemPrompt,
    tools: tools);
var session = await agent.CreateSessionAsync(cancellationToken);
return (agent, session);
```

示意（模式一 `fixed_pipeline` 的 Agent 构造；模式二同样使用无工具 QA Agent + 注入/过滤历史但由编排器准备合并证据；模式三改用通用工具 + 知识库 `AITool` + 用户提示词，见 §9.8.5；普通模式保持上面的现有路径）：

```csharp
if (settings.KnowledgeQa.Enabled)
{
    // 与 Agent 共用同一 chatClient，避免重复构造提供商/读 Key
    var qa = _knowledgeQaRuntimeFactory.Create(chatClient, settings.KnowledgeQa);

    var provider = new TextSearchProvider(
        (_, _) => Task.FromResult(qa.GetInjectedResults()),   // 只返回本轮预检缓存
        new TextSearchProviderOptions
        {
            SearchTime = TextSearchProviderOptions.TextSearchBehavior.BeforeAIInvoke,   // 1.29.0 的真实枚举值
            RecentMessageMemoryLimit = 0,                    // 查询扩展由 QaQueryBuilder 做
            ContextPrompt = KnowledgeQaPrompts.ContextPrompt,
            CitationsPrompt = KnowledgeQaPrompts.CitationsPrompt,
        },
        loggerFactory);

    // 必须显式配置历史存储过滤器：默认 InMemoryChatHistoryProvider 会把
    // TextSearchProvider 注入的 user 消息存进 AgentSession（实测），
    // 导致 SessionJson 含证据原文、下一轮重复发送旧证据。判定与签名见 §9.5/P0。
    var history = new InMemoryChatHistoryProvider(new InMemoryChatHistoryProviderOptions
    {
        StorageInputRequestMessageFilter = QaHistoryFilters.RemoveInjectedContext,
        // 1.29.0 另有 StorageInputResponseMessageFilter，按实测需要一并配置。
    });

    var options = new ChatClientAgentOptions
    {
        Name = "RackAgent",
        // 1.29.0 的 ChatClientAgentOptions 没有 Instructions/Tools 直接属性：
        // 指令与工具都在 ChatOptions 上；QA 只设 Instructions，Tools 留空。
        ChatOptions = new ChatOptions { Instructions = KnowledgeQaPrompts.Instructions },
        ChatHistoryProvider = history,                        // 关键：过滤注入消息
        AIContextProviders = new AIContextProvider[] { provider },
    };

    var agent = chatClient.AsAIAgent(options);                // options 重载；QA 不挂工具
    var session = await agent.CreateSessionAsync(cancellationToken);
    return new AgentRuntime(agent, session, qa);
}

// 普通模式：保持现有三参数/工具路径不变
```

实现要点与坑：

- `TextSearchProvider` 是 `sealed`（继承链 `MessageAIContextProvider → AIContextProvider`），不要尝试派生它；`TextSearchResult` 是 `TextSearchProvider` 的嵌套类型。其构造函数在 1.29.0 中为 `(searchAsync, options = null, loggerFactory = null)`。
- `ChatClientAgentOptions.AIContextProviders` 是 `IEnumerable<AIContextProvider>` 且可读写；用对象初始化器整体赋值。`AsAIAgent(name, instructions, tools)` 旧重载没有上下文提供者参数，QA 分支必须用 options 重载。
- **`ChatHistoryProvider` 必须显式设置**：只加 `TextSearchProvider` 而用默认历史提供者时，注入消息会被存进 `AgentSession` 并被后续轮次再次发送（见 §9.5 的实测）。用 1.29.0 的 `InMemoryChatHistoryProviderOptions.StorageInputRequestMessageFilter` / `StorageInputResponseMessageFilter` 丢掉注入消息，过滤器识别的 `AuthorName`/标记在 P0 用打印真实注入消息的方式确定。不要以为 `RecentMessageMemoryLimit=0` 会阻止持久化——它不控制历史存储。若这些过滤器无法满足（升级 API 变化），可自定义 `ChatHistoryProvider` 子类只存储普通消息，但必须由 §9.5 的三条断言守门。
- **1.29.0 的 `ChatClientAgentOptions` 本身没有 `Instructions` / `Tools` 属性**（经程序集反射核对）：它们位于 `ChatClientAgentOptions.ChatOptions`（`Microsoft.Extensions.AI.ChatOptions.Instructions` / `Tools`）上。现有 `AsAIAgent(name, instructions, tools)` 重载会在内部把这些值放进 `ChatOptions`；手工用 options 构造时不要把 `Instructions` 直接写在 `ChatClientAgentOptions` 上，否则编译不过。`ChatClientAgentRunOptions` 只带 temperature/maxTokens；按现有代码，运行期与 Agent 级 ChatOptions 会合并且指令生效（既有 `AsAIAgent(name…)+RunOptions` 已如此），实施时以 spike 再确认。
- `TextSearchProvider` 的具体注入格式（`ContextPrompt`、`ContextFormatter`、`CitationsPrompt` 的实际行为）在实施第 0 步要做一个最小 spike 用真实模型验证；如果 `TextSearchResult.Text` 已被 Provider 追加固定模板，应按实际行为调整 `KnowledgeQaPrompts` 文案，但**不得改变“预检决定证据、Provider 只负责注入”的分工**。
- `IChatClient` 实例同时用于 `KnowledgeQaRetriever` 与 Agent。导航在 `RunStreamingAsync` 之前调用，单实例串行使用；`AgentService` 的 `_isRunning` 确保同一时刻只有一个运行。若未来改为并发会话，需另建每轮运行作用域，不能共享 `qa` 缓存。
- `AgentService` 中 `_agent/_session` 改由 `AgentRuntime` 持有（或将 `KnowledgeQaRuntime` 作为独立字段但同生命周期重建）。`IAgentFactory.CreateAsync` 返回类型从 tuple 改为 `AgentRuntime`（同步改 `IAgentFactory` 接口及调用点）。启用知识库时，`AgentFactory` 不再直接写死 QA 分支，而是通过 `KnowledgeQaModeRegistry` 调用所选 `IKnowledgeQaMode.CreateRuntimeAsync`；`AgentService.SendAsync` 把 QA 轮次委托给 `runtime.QaMode.ExecuteTurnAsync`。模式一实现保持本节与 §9.1–§9.7 的现有构造/流程；模式二/三按 §9.8 构造各自的 Agent 与执行流程。
- 模型能力参数仍由 `AgentService._runOptions` 提供；`ChatClientAgentRunOptions(_runOptions.Clone())` 不变。导航调用直接 `IChatClient.GetResponseAsync`（或等价）；**不需要也不应强塞 temperature**，导航与生成都遵循同一能力收敛规则。导航可只设 `MaxOutputTokens`（需在 spike 复核）；不在本稿写死数值。

### 10.4 `TreeNavigator` 与提示词约束

- `TreeNavigator` 输入：`IChatClient`、`ITreeRepository`、`IKnowledgeQaTokenizer`、日志；不直接依赖 SQLite 连接，因此在纯 JSON 模式下也可用。
- 每轮提示的硬约束：
  - 只能从给出的 `nodeId` 中选择；输出严格 JSON（三个字段 `drillDown`/`answerNodes`/`reason`）；未知 ID 丢弃；重复 ID 去重。
  - 不要求模型生成完整节点 ID 映射/章节路径（程序已给）；不要传全文，只传目录/摘要/范围/字数。
  - **可作答节点只能是叶子**：`answerNodes` 中的内部节点必须并入 `drillDown` 继续下钻，不能直接返回；`drillDown` 中的叶子则可并入答案。`drillDown` 为空时结束；达到 `MaxNavigationDepth` 仍要求下钻的内部节点，从其叶子后代按词面得分取最多 `TopKChapters` 个作为降级命中（不再调用模型，记 `Degraded=true`），不直接返回内部节点父块。
  - 最终每个文档的答案只含叶子并按 `nodeId` 去重（叶子之间不存在祖先/后代冲突），按树先序排序；`QaSource.Reason` 记录导航给出的理由/降级标记。
- 词面打分回退：用 `IKnowledgeQaTokenizer` 的 token 与节点 `title + summary + sectionPath` 交集计数（可加权标题），平分按树先序；仅在全 LLM 解析失败时使用并记录 `Degraded=true`。它不得跳过 `ready/active` 过滤或 BM25 候选。
- 日志只记 `docId/nodeId/耗时/调用次数/是否有降级`，不记 API Key。`reason` 可进诊断日志，不进会话。

### 10.5 BM25 查询与分词（示意）

```csharp
// IKnowledgeQaTokenizer.TokenizeForIndex(text) / TokenizeQuery(text) 输出同一套规范化 token
// 查询构造：tokens.Select(t => "\"" + t.Replace("\"", "\"\"") + "\"").DefaultIfEmpty()
//          → string.Join(" OR ", ...)
const string sql = """
    SELECT d.doc_id
    FROM docs_fts
    JOIN docs d ON d.doc_id = docs_fts.doc_id
    WHERE docs_fts MATCH $q
      AND d.is_active = 1
    ORDER BY bm25(docs_fts)
    LIMIT $limit;
    """;

using var cmd = conn.CreateCommand();
cmd.CommandText = sql;
cmd.Parameters.AddWithValue("$q", matchExpression);
cmd.Parameters.AddWithValue("$limit", limit);
```

- 查询方法只接受 `QaQueryBuilder`/tokenizer 产出的安全表达式并参数化 `$q`；直接把用户输入当查询 token 不安全。
- 查询 token 为空（输入只有标点/停用词）时不执行 SQL，直接返回空候选 → 无命中拒答。
- FTS5 索引重建：先 `DELETE FROM docs_fts`（或 drop/recreate）再按 `docs` 中所有 active 文档重新分词写入；只在 `sqlite_bm25` 时做。重建过程中关闭检索对 FTS 的依赖（或等待完成）。

### 10.6 事件、ViewModel 与持久化代码改动清单

| 文件 | 改动 |
|---|---|
| `Models/AgentStreamEvent.cs` | 增加 `AgentStreamEventKind.QaSources`；记录追加 `IReadOnlyList<KnowledgeQaSource>? Sources = null`（放最后，保持现有调用兼容） |
| `Models/KnowledgeQaSource.cs`（新） | §9.7 的可序列化来源模型 |
| `Models/ConversationSnapshot.cs` | `PersistedMessage` 增加 `Sources`（可空、camelCase 序列化时 `WhenWritingNull`） |
| `Models/ConversationDocument.cs` | `Version` 新文档写 2；旧 Version=1 仍能反序列化（可选）；新增知识库应用模式增量：可选 `QaState`（`ConversationQaState`，旧会话缺省为空） |
| `Models/KnowledgeQaOptions.cs` | 增加 `ApplicationMode` 及模式二/三配置字段与校验/Clone；模式 ID 常量集中定义 |
| `Services/AgentService.cs` | `_agent/_session` → `AgentRuntime`；QA 分支委托 `IKnowledgeQaMode.ExecuteTurnAsync`（模式一保留现有预检/零命中/缓存/流式流程）；`finally` 清缓存；Reset/Restore/Switch 清最近提问缓冲并通知模式状态；其余逻辑不变 |
| `Services/AgentFactory.cs` / `KnowledgeQaRuntimeFactory.cs` | 新增 `KnowledgeQaModeRegistry` 解析；模式一/二构造无工具 QA Agent + 注入/过滤历史，模式三构造通用工具 Agent + `knowledge_query` 工具；具体见 §9.8.2 |
| `RackAgent.KnowledgeQa/Modes/*`（新） | `IKnowledgeQaMode` 及三种模式实现、查询规划/会话状态、证据账本、知识库工具与工具历史脱敏 |
| `ViewModels/MainViewModel.cs` | 处理模式三的增量 `QaSources` 快照（按 docId/nodeId 合并更新当前助手消息来源）；持久化 `ConversationDocument.QaState`；模式二/三状态文本展示；旧会话默认空状态 |
| `ViewModels/ChatMessageViewModel.cs` | 增加 `Sources` 属性（可观察/通知） |
| `ViewModels/MainViewModel.cs` | Progress 回调处理 `Status`（状态文本）与 `QaSources`（挂来源）；`BuildDocument` 写入 Sources；`ReplaceMessages` 恢复 Sources；旧会话无 Sources 时为空 |
| `Views/MainWindow.xaml` | 助手消息模板中增加来源卡片 `ItemsControl`（视觉树见 §11.3） |
| `Services/AgentFactory.cs`、`Services/IAgentFactory.cs` | QA 分支构造 options + Provider；返回 `AgentRuntime`；普通分支原样 |
| `Services/SettingsStore.cs`、`Models/AppSettings.cs`、`ViewModels/SettingsViewModel.cs`、`appsettings.json` | 见 §6.3 |
| `App.xaml.cs` | 注册 `IKnowledgeQaIngestor`、`IKnowledgeQaLibrary`、`IKnowledgeQaRetriever`、`KnowledgeQaRuntimeFactory` 等单例；启动时初始化库/索引校验（失败只记日志/设置错误状态，不阻断普通模式启动） |

### 10.7 DI 与启动流程

`App.xaml.cs` 当前注册顺序：设置、会话、UiState、凭证、工具目录/加载器/注册表/确认、模型目录、两个 `IChatClientFactory`、`IAgentFactory`、`IAgentService`、对话框、ViewModel、窗口。新版在 `IAgentService` 之前加入（示例命名）：

```csharp
builder.Services.AddSingleton<IKnowledgeQaIngestor, KnowledgeQaIngestor>();
builder.Services.AddSingleton<IKnowledgeQaLibrary, KnowledgeQaLibrary>();
builder.Services.AddSingleton<IKnowledgeQaRetriever, KnowledgeQaRetriever>();
builder.Services.AddSingleton<KnowledgeQaRuntimeFactory>();
// 知识库应用模式策略：每个模式独立实现，注册表按 ApplicationMode 解析
builder.Services.AddSingleton<IKnowledgeQaMode, FixedPipelineQaMode>();
builder.Services.AddSingleton<IKnowledgeQaMode, ConversationalQaMode>();
builder.Services.AddSingleton<IKnowledgeQaMode, ToolCallingQaMode>();
builder.Services.AddSingleton<KnowledgeQaModeRegistry>();
```

启动时在 `settingsStore.Load()` 后、`agentService.ApplySettingsAsync(settings)` 前完成知识库的轻量初始化（读 catalog，必要时按启用模式校验/重建派生索引；**不要**在启动时做 LLM 调用）；初始化失败写入日志，若 `KnowledgeQa.Enabled=true` 则让 Agent 构建失败并在 UI 显示原因，普通模式照常启动。`MainWindow`/`SettingsWindow` 的 ViewModel 通过 DI 拿依赖（现有风格是构造函数注入），新窗口 ViewModel 同样注册为 transient。

---

## 11. 界面设计（WPF）

### 11.1 设置窗口新增「知识库问答」Tab

`SettingsWindow.xaml` 现有三个 TabItem（通用 / 模型 / 工具）。新增第四个 TabItem `Header="知识库问答"`，仅放最低限度、必须由用户控制的项：

- `启用知识库问答模式` 复选开关 + 说明：“开启后所有对话进入知识库应用模式；具体行为由应用模式决定。保存后重建 Agent，历史消息保留。”
- `应用模式` 下拉框（新增）：`固定流水线（当前）`、`多轮编排`、`通用工具调用`，下方显示当前模式的一句话说明与约束提示：
  - 固定流水线：单次检索、严格证据拒答、无通用工具；
  - 多轮编排：支持多轮改写/补充检索/澄清、严格证据拒答、无通用工具；
  - 通用工具调用：挂载启用通用工具，知识库查询作为一个只读工具；允许模型使用通用工具与自身知识，证据约束较弱。
- 状态摘要：当前存储模式（只读）、当前应用模式（只读/与下拉框一致）、知识库路径（只读，`AppContext.BaseDirectory\knowledge` 的绝对路径显示，可复制）、活动/全部文档数量、索引状态（ready / 重建中 / 失败）。
- `打开知识库…` 按钮 → 打开 `KnowledgeLibraryWindow`；`重建索引` 按钮（带确认/进度）。
- 高级参数（TopK、候选数、深度、节点数、RecentTurns、ConversationHistoryTurns、EnableQueryRewrite、ReusePreviousEvidence、MaxSupplementalRetrievalRounds、EnableClarification、MaxKnowledgeToolCalls、MinImageSide、StorageType、CaptionModel、ModuleFilter）本期**不强制**全部做成控件；可在 `appsettings.json` / `settings.json` 手改，窗口至少显示 “高级参数见 settings.json” 的说明。若做控件，须与 §6.1 同步校验；`ApplicationMode` 与模式相关字段随保存完整带入，不得因切换模式丢失。
- 保存时：`SettingsViewModel.SaveAsync` 必须把 `KnowledgeQa` 完整对象带入 `new AppSettings`（含用户未在 UI 中改过的高级字段），并在 `_settingsStore.Save` **之前**做 `KnowledgeQaOptions.Validate()`；校验失败只设 `StatusMessage` 并留在窗口，不保存/不关窗（见 §6.4）。校验通过才走既有 `Save → ApplySettingsAsync → RequestClose(true)`。
- 「通用」页的 `SystemPrompt` 在模式一/二下无效、在模式三下生效并追加知识库工具指引：在该页或「知识库问答」Tab 按当前应用模式给出明确提示；不要假装它在所有模式下都生效。

### 11.2 知识库窗口 `KnowledgeLibraryWindow`

建议独立窗口（从设置 Tab 打开），沿用现有圆角按钮/浅色风格。布局：

```text
┌ 知识库 ────────────────────────────────────────────────┐
│ 存储: json（只读）  文档: 12 活动 · 14 全部  索引: 就绪    [重建索引] [关闭] │
│ [导入文档…]   模块筛选: 全部 ▼   □ 显示已归档                   │
├────────────────────────────────────────────────────────┤
│ 标题                 版本    模块      状态        操作      │
│ XX仪器操作手册        3.2     校准模块  ● 活动/就绪  删除      │
│ YY分析仪手册          1.0     测量模块  ○ 已归档     删除      │
│ ZZ文档                1.0     -         ✕ 失败: 扫描页… 重试/删除 │
├────────────────────────────────────────────────────────┤
│ 导入进度：ZZ文档.pdf  [解析 35%] [取消]                     │
└────────────────────────────────────────────────────────┘
```

- 导入表单（对话框或内联）：文件选择（过滤 `*.docx;*.pdf`）、标题（默认文件名）、模块、文档类型、版本（必填）；显示 SHA 重复或同 `docKey` 版本替换确认提示。导入开始后按钮禁用，显示阶段进度、可取消。
- 失败条目保留可读错误（如“第 3、7 页疑似扫描页，本版本不支持 OCR”），可删除；成功条目显示活动/归档（`isActive`）。删除需确认；删除活动版本后有旧归档不自动激活，提示用户重新导入或选择版本（一期不做“设为活动”按钮，若加则在后续版本冻结规则）。
- 重建索引：显示“正在重建 SQLite/BM25 索引…”进度，失败给错误；重建期间允许聊天（回退 JSON）。知识库列表操作与导入用同一写锁，避免同时改 catalog。
- 导入/删除期间可以继续现有聊天（读旧快照）；正在生成回答时允许导入，但新文档在 `ready` 之后的下一次提问才可见。不要为导入阻塞 UI 线程。

### 11.3 主聊天窗口

- 标题栏/状态区：现有模型状态旁增加“知识库问答”徽标/状态文本（仅在 `KnowledgeQa.Enabled=true` 时显示，如 `知识库问答 · 固定流水线 · 就绪`、`知识库问答 · 多轮编排 · 检索中…`、`知识库问答 · 通用工具调用`）；不改变按钮语义和布局结构。
- 回答过程中：`Status` 事件更新状态栏/临时提示为“正在检索知识库…”（模式一预检、模式二初始检索/补充检索、模式三工具调用期间）；模式二可按“正在理解问题 → 正在检索知识库 → 正在补充检索 → 正在生成回答”分阶段；助手气泡仍按现有 AssistantText 流式追加，用户问题先显示。模式三的 `knowledge_query` 工具调用沿用 ToolCall/ToolResult 事件显示。
- 助手消息模板：`MarkdownView` 下方增加（模式三的来源需支持按知识库工具调用增量更新/合并，以 `docId+nodeId` 去重）：

```text
[1] 《XX仪器操作手册》v3.2 · 第三章 校准 > 3.2 零点校准 · 第 18–20 页
    [缩略图] [缩略图]                           [展开/收起]
[2] 《YY分析仪手册》… · 第 5 页
↑ 来自 KnowledgeQaSource 列表；Rank 对应正文 [n]；缩略图折叠/懒加载
```

- 来源卡片显示：编号、文档标题、章节路径、定位文本（PDF 页/页范围；Word 段落可只显示章节）、可选截图缩略图。默认折叠截图；点击展开/打开原图；文件缺失显示占位。旧会话无 Sources → 不渲染该区域，完全照旧。
- 没有检索证据时：助手消息是 §9.4 的固定文案，来源区域为空；不要用红色错误样式（这是正常拒答，不是异常）。检索本身异常（网络/DB 损坏）才用 Error 气泡。
- 用户停止生成：关闭忙碌状态（沿用现有逻辑），不发送 QaSources（或仅当成功完成后发）。
- 现有左侧会话栏、回收站、重命名、折叠、Markdown 渲染不因本功能改变。

### 11.4 状态与错误文案（建议）

| 场景 | 位置/形式 | 文案要点 |
|---|---|---|
| 预检中 | 状态栏 | 正在检索知识库…（模式二可显示理解问题/补充检索阶段） |
| 零命中 | 助手消息 | 模式一/二：§9.4 固定拒答 + 库为空时附导入提示；模式二可澄清；模式三：工具返回无命中结果，由模型决定后续 |
| 模式三未调用知识库 | 状态/调试 | 提示“通用工具调用模式未检索知识库/证据约束较弱”，用于区分模式语义 |
| 模式二澄清 | 助手消息 | 正常澄清提问，不用红色错误样式；记录 PendingClarification |
| 扫描件 | 导入失败详情 | “第 x、y 页疑似扫描页：未检测到文本层；本版本不支持 OCR，已终止导入。” |
| 非支持格式 | 导入预检 | “仅支持 .docx 与含文本层的 PDF。” |
| 重复文件 | 导入提示 | “该文件已导入知识库（SHA-256 相同）。” |
| 版本冲突 | 导入确认 | “已存在同一文档的另一个版本，是否替换为新的活动版本？旧版本将归档。” |
| 未配置默认模型 | 导入预检/发送错误 | “尚未配置默认模型，请先在设置中选择。” |
| 存储类型非法 | 设置保存/发送错误 | 明确指出只允许 `json` / `sqlite` / `sqlite_bm25` |
| BM25 不可用 | 设置/重建错误 | “当前 SQLite 未启用 FTS5，无法进入 sqlite_bm25 模式；请改用 sqlite 或更换构建。” |
| caption 失败 | 导入警告（不阻塞） | “图片描述生成失败，已保留图片但不含 caption（不影响入库）。” |
| 索引重建中 | 知识库状态 | “正在重建索引… 此期间检索使用 JSON 基础层。” |

---

## 12. 图片理解、PageIndex 与 BM25 的约束

### 12.1 图片理解

- 可选、具体调用走 `CaptionModel` 已配置的视觉模型，经宿主 `IChatClientFactory` 创建 `IChatClient`；不新增第二套 VLM 协议、SDK 或密钥存储（这一变化来自当前代码只有 OpenAI 兼容 / Responses 两类工厂）。
- 只上传图片内容与该图片的说明提示，不上传整篇文档、用户问题或对话记录；使用云端模型会把图片发到对应服务商，涉密文档必须用本地视觉模型或关闭 caption。caption 结果与模型标识写入 `images`，与文档同生命周期。
- 去重先于 caption；过滤阈值 `MinImageSide` 默认 80 px；同一文档同 SHA 图片只保留一条。caption 失败不阻断；无 caption 的图片不能参与文本召回，但元数据与缩略图仍可用。
- 页面渲染（Docnet.Core）是显式可选项，默认关闭；开启时 `RenderPageImages` 会在每页生成页面图并进入同一图片管线，数量/成本更高。PDFium 原生库随包分发；不在 Linux/macOS 上承诺支持（宿主本身是 WPF Windows）。

### 12.2 PageIndex 树

- 树生成用默认模型的结构化 JSON 输出，**树只基于文本与定位符**，可与 caption 并行；节点 ID/路径由程序生成，不完全信任模型。
- 导航只传目录级信息（title/summary/locator/charCount），不传全文；模型输出 `drillDown`/`answerNodes` 都被限制在给定 frontier 内；深度、每层节点数、总命中数都有上限。实际 LLM 调用量需埋点记录。
- **只有叶子可作为作答证据**：命中叶子后取它的完整父块（其完整章节原文），避免步骤跨块截断；内部节点只做导航（其整棵子树父块不注入）。超长叶子在入库时已转成内部节点并拆出合成叶子；导航用 `charCount` 引导继续下钻，不截断原文。
- 树生成、图片 caption 失败重试次数、提示词版本应写入实现常量/日志，便于复现与升级（没有实现前不写“已验证”）。

### 12.3 BM25

- 只做文档级初筛，与树导航职责分离：BM25 选文档，导航选章节；不做切块级融合。默认关闭；仅 `StorageType=sqlite_bm25` 时存在 `docs_fts`。
- 中文用应用层 tokenizer（CJK 二元 + 拉丁词小写）预处理索引和查询；`unicode61` 仅作为 FTS 的 token 分隔/匹配器。查询 token 逐个加引号并用 `OR` 组合，参数化 `$q`，绝不拼用户原文。排序显式 `bm25()`。
- 启用前校验 FTS5 可编译；版本变更/索引不一致时按 §5.6 重建。空查询 token → 不执行 SQL → 无命中。

### 12.4 向量 / Milvus（仅远期，不做）

一期不引入 Embedding、向量库或 `Microsoft.Extensions.VectorData` 依赖。出现以下任一情况时再单独立项评估：

- 向量规模达到百万级；
- 需要多人并发共享检索服务（这本身超出本桌面单机形态）；
- 需要库内 `hybrid_search` 与内置分词器托管融合；
- 重新引入向量语义检索需求。

届时用 `Microsoft.Extensions.VectorData` 抽象切换提供程序的思路只作为备选，不在本稿建表、不引入包。硬件预算按届时整套依赖重新评估，不作为本期约束。

---

## 13. 部署方案与硬件要求

- **发布形态**：继续用 WPF 单文件自包含发布，沿用 README 命令与 `IncludeNativeLibrariesForSelfExtract=true`；平台为 Windows 10/11 x64。新增 `Microsoft.Data.Sqlite` 的 `e_sqlite3` 原生库、可选 `Docnet.Core` 的 PDFium 原生库必须随发布包分发并在单文件解压后可用；发布后需在干净机器验证原生库加载。`RackAgent.KnowledgeQa.dll`、PdfPig、OpenXML 随宿主一起打包。
- **数据位置与随包发布**：知识库根是 `<exe 所在目录>\knowledge`（`AppContext.BaseDirectory\knowledge`）；`RackAGENT_KNOWLEDGE_DIR` 仅作测试/隔离覆盖。预处理完成后把 `knowledge\` 与 exe 发布产物一起打包，用户机无需再次解析；备份/迁移复制 `knowledge\` 即可（JSON 基础层可重建 SQLite/FTS）。发布脚本不得在升级 exe 时删除/覆盖该数据目录。应用更新包应把 `knowledge\` 视为用户数据；只读安装目录的导入/重建会明确失败，不静默改存 AppData。不改现有会话、密钥、设置文件位置。
- **模型**：
  - 默认模型（树生成、导航、生成）：用户现有提供商配置。要私有化就配本地 OpenAI 兼容服务（如 Ollama / vLLM）；因现有工厂要求 Key 非空，本地服务也要在设置中填一个占位 Key（服务端忽略即可）。使用云端模型时，问题、检索证据、文档正文片段会发送到该服务，不满足“全部数据不出内网”的承诺，需在部署说明里写清。
  - VLM caption（可选）：同一提供商抽象中的视觉模型；本地 Qwen-VL 等或外部 API；外部按 Token 计费，本地显存需求按模型。默认 `CaptionModel=null`，不增加默认硬件要求。

| 组件 | 部署形态 | 资源占用 |
|---|---|---|
| RackAgent WPF 宿主 | 本机单进程、单实例 | 基础内存约数百 MB；新增模块常驻开销与知识库规模相关 |
| JSON 基础层 | `knowledge/storage/json` | 树/块/图片元数据文本，体积小、可直接查看 |
| SQLite + 可选 FTS5 | `knowledge/index/knowledge.db` | 单文件，大小近似文本索引 + FTS 倒排；无向量索引 |
| PdfPig / OpenXML | NuGet 托管库，随包 | 无 Python 运行时；解析在后台任务执行 |
| Docnet.Core（可选） | 默认不启用；启用时捆绑 PDFium 原生库 | 逐页渲染增 CPU/内存与图片体积；仅在 `RenderPageImages=true` 使用 |
| 默认 LLM（本地 Ollama/vLLM 或 API） | 本地进程或已配置远程服务 | 本地 7B 级建议至少 8GB 显存更流畅；CPU 可跑但慢。导航+生成共用它，调用量见 §15 |
| 可选 VLM | 现有提供商中的视觉模型 | 外部按 Token 计费；本地 7B 级视觉模型通常需 14GB 级显存（按具体模型核实） |
| 图片存储 | `<exe 目录>\knowledge\images` | 数百 MB 起，取决于文档截图数量与页面渲染开关 |

最低配置建议：**4 核 CPU / 8GB 内存 + 可用默认模型**（模型为远程或本地小模型时）；追求本地 7B 级模型生成速度建议 8GB 显存以上；本地做图片理解按所选用 VLM 的显存要求另行规划。所有数值是规划建议，不是实测结论。

---

## 14. 实施计划与验收

### 14.1 里程碑（约 8 周，单人估算；未实现前均为计划）

| 阶段 | 时间 | 内容 | 退出条件 |
|---|---|---|---|
| P0 Spike | 第 1 周前半 | 锁定新包版本并登记许可；用真实 `IChatClient` 验证 `TextSearchProvider` 注入；**实测 1.29.0 默认历史会把注入消息写入 SessionJson，必须实现过滤式 `InMemoryChatHistoryProvider` 并验证单轮/连续两轮断言**；验证 PdfPig / OpenXML / SQLite FTS5 基础 API | spike 记录存入仓库；过滤方案与提示词格式冻结；SessionJson 不含证据；不对主分支造成破坏 |
| P1 基础层与入库 | 第 1–2 周 | `RackAgent.KnowledgeQa` 工程、Options/Settings 接线、JSON 基础层、catalog、docx/PDF 解析、扫描件检测、图片抽取、simple library UI | 隔离夹具下：文本 PDF 与 docx 可入库为 ready；扫描 PDF 抛错且不产生 ready；设置保存不丢 `KnowledgeQa` |
| P2 树、切块与问答链路 | 第 3–4 周 | 树生成+校验、父/子块、`KnowledgeQaRetriever`、`AgentFactory/AgentService` 预检+注入、固定拒答、来源事件与基础来源卡片 | 20 题基线可完成端到端回答；零命中不调用生成；来源 [n] 与卡片对应；旧会话可读 |
| P3 图片、引用持久化与评测 | 第 5–6 周 | 可选 caption、截图缩略图/展开、来源持久化与恢复、完整知识库窗口、提示词迭代、基线评测脚本/人工评分 | 验收指标（§14.4）在基线集达标；重启后来源与缩略图仍显示；caption 失败不阻断 |
| P4 SQLite / BM25 | 第 7 周 | SQLite 仓储、JSON→SQLite 重建、可选 FTS5 索引、tokenizer/查询安全、模式切换与性能对比 | `sqlite` / `sqlite_bm25` 夹具通过；从 JSON 重建后结果一致；关闭 BM25 时无 `docs_fts` |
| P5 打包与验收 | 第 8 周 | 单文件发布、原生库验证、备份恢复演练、许可清单、README/DESIGN 文档指针、最终回归 | Release 构建 0 错误；干净机器发布包可用；验收清单签字/记录 |

### 14.2 任务拆解（按文件/能力）

1. **契约与配置**：`KnowledgeQaOptions`、`AppSettings`、`AppSettings.Clone`、`SettingsStore` 默认节继承/归一化、`SettingsViewModel` 保留字段与校验、`appsettings.json` 示例。
2. **解析器**：`DocxParser`（OpenXML 正文/样式/关系/图片）、`PdfParser`（PdfPig 文本/页码/图片）、`TextLayerDetector` 与 `ScanNotSupportedException`、`KnowledgeQaTokenizer`。
3. **入库与存储**：`KnowledgeQaIngestor` 状态机；JSON 读写 + catalog 原子写；`ImageExtractor`；`TreeBuilder` + 校验；`Chunker`；`StoragePipeline`；`SqliteStorageLayer` DDL/事务；`SqliteBm25StorageLayer`；`KnowledgeQaReindexService`。
4. **检索与 Agent 集成**：`KnowledgeQaRetriever`、`TreeNavigator`、`QaQueryBuilder`、`KnowledgeQaRuntime`、`AgentRuntime`/`IAgentFactory` 改造、`AgentService` 预检/零命中/清缓存/最近提问缓冲、`KnowledgeQaPrompts`。
5. **UI 与持久化**：`KnowledgeLibraryWindow` + VM；`SettingsWindow` 新 Tab；`MainWindow` 来源卡片；`AgentStreamEvent.QaSources`、`ChatMessageViewModel.Sources`、`PersistedMessage.Sources`、`MainViewModel` 映射与保存恢复。
6. **验证与发布**：测试夹具（合成/可分发的小 PDF/docx、无文本层 PDF、含图文档）、FTS5/SQLite 重建、`RackAGENT_KNOWLEDGE_DIR`（知识库）/`RackAGENT_DATA_DIR`（设置会话）隔离冒烟、知识库目录随 exe 复制后可用性验证、Release 构建、发布原生库检查、许可清单与 README/DESIGN 链接。

### 14.3 验证与测试方案（计划）

以仓库现有方式为主：`dotnet build -c Release` 必须 0 错误；测试时用 `RackAGENT_KNOWLEDGE_DIR` 把知识库指向临时目录、用 `RackAGENT_DATA_DIR` 隔离设置/会话（不要动真实 `%AppData%` 或 exe 目录下的知识库）；如新增 `RackAgent.Tests`，可用 xUnit 覆盖 core 的无 WPF 逻辑。至少覆盖：

**A. 配置与兼容**
- `StorageType` 三个合法值映射到正确层组合；未知值在 QA 启用时给中文错误、不静默变 json；数值越界被拒绝。非法配置时 `SettingsViewModel.SaveAsync` 不调用 `_settingsStore.Save`、不关窗并显示 `StatusMessage`（因为现有代码保存后会无条件关窗，必须用此测试守门）。
- 用旧 `settings.json`（没有 `KnowledgeQa`）加载 → `Enabled=false` 且继承 appsettings 默认；`SettingsViewModel.SaveAsync` 在只改模型/工具时保留 `KnowledgeQa`；`Clone()` 深拷贝（改副本不影响原对象）。
- `KnowledgeQa.Enabled=false` 的 Agent 构建/工具挂载/指令构造与基线行为一致（回归现有冒烟：工具集 3 个、10 个工具、确认开关等，按 DESIGN.md §13 既有项）。

**B. 入库与存储**
- 文本层 PDF 与 `.docx` 各一份夹具：解析不丢正文、节点 locator 合法、每节点有 parent、子块是父块连续子串、catalog→ready、JSON 文件可读；Word 不产生虚假页码（`locatorKind=paragraph`）。构造超长章节夹具：验证超长叶子被转为内部节点并拆成合成叶子后，每个**叶子**父块 ≤ `MaxParentChunkChars`、内部节点不会成为命中的 QaSource、原文无截断/数字与错误码未被切开。
- 无文本层/扫描 PDF 夹具：抛 `ScanNotSupportedException`，消息含页码；文档 `failed`；无 ready 文档参与检索；无正式索引残留（或仅可重试的 JSON 状态）。
- SHA 重复不新建；同 `docKey` 新版本确认后旧文档 `isActive=false`，检索候选只含新文档；取消/失败不影响旧库与已有文件。
- `sqlite`：DDL 创建、单事务失败回滚；从 JSON 重建后的 docs/trees/chunks/images 与 JSON 语义一致；`json` 模式不创建 DB；`sqlite_bm25` 才创建 `docs_fts` 且 FTS 查询返回 doc_id/活动过滤正确；伪造 FTS5 可用性为 0 时明确报错。
- BM25 查询安全：用户输入 `" OR *`、括号、引号、特殊 MATCH 语法不会进入 MATCH 原文；只传 tokenizer 输出并参数化；无 token 直接空。中文二元切分下典型术语/错误码可召回。
- JSON 原子写与 catalog 损坏重建：模拟半写/损坏索引恢复，不丢 ready 文档的源数据。
- 数据根：默认路径等于 `Path.Combine(AppContext.BaseDirectory, "knowledge")` 而不是 `%AppData%`；设置 `RackAGENT_KNOWLEDGE_DIR` 时只改变知识库根（设置/会话仍按 `RackAGENT_DATA_DIR`/AppData）；把 `knowledge\` 与 exe 一起复制到另一个目录后，文档、图片、来源路径仍可用；模拟只读目录时写操作返回明确错误且不在 AppData 新建知识库。

**C. 检索与问答**
- 用假 `IChatClient` 驱动导航：返回合法 `drillDown/answerNodes` 时得到预期 QaSource，深度/节点上限生效；非法 JSON 重试 1 次后词面回退（`Degraded=true`）；网络异常发 Error 且不生成猜测。
- 零命中：`RetrieveAsync` 返回空 → 断言生成 `IChatClient` **未被调用**、无工具调用、UI 收到固定拒答 AssistantText；库为空时附导入提示；同时断言 `AgentSession` 未新增该轮而 `ConversationDocument.Messages` 保存了该问答（已知 UI-only 语义，见 §9.4）。
- 有命中：`TextSearchProvider` 的委托返回本轮缓存；预检后不再调用第二遍导航；按 `TopK` 排序与去重正确；只命中叶子（内部节点不会被当答案）且父块原文完整（含整节步骤）而不是子块；超长叶子拆分后仍覆盖原文。
- 证据不污染会话：一次问答后 `ConversationDocument.Messages` 只有普通消息与结构化 `Sources`；`SerializeSessionAsync` 的 `SessionJson` 不含证据父块全文/注入文本/图片字节；连续两轮时第二轮发给 fake client 的上下文只含当前一份证据、上一轮证据不重现。**默认 `InMemoryChatHistoryProvider` 不满足，必须由过滤配置通过本测试**（已复现默认会存进 SessionJson 并累积）。
- QA 模式不挂载工具：假工具集启用时 `Agent` 构建的 tool 列表为空（或与实现约定一致）；普通模式仍含启用工具。
- 模型能力：`ModelCapabilities.Build` 对推理模型去掉 temperature 的行为不受 QA 影响；QA 不额外添加写死 temperature。
- 引用链路：`QaSources` 事件 → `ChatMessageViewModel.Sources` → `PersistedMessage.Sources` → 重建会话后仍存在；旧会话（无 Sources）加载不报错；图片来源文件被删后占位不崩。

**D. UI 冒烟**
- `SettingsWindow` 新 Tab XAML 能在运行时解析构造（现有做法）；`KnowledgeLibraryWindow` 构造/打开/关闭正常；导入进度与取消按钮状态正确。
- `MainWindow` 在 QA 关闭时布局与交互不变；开启时来源卡片/缩略图展开/折叠正常；`dotnet build -c Release -t:Rebuild` 错误数为 0。

**E. 真实联调（人工）**
- 用已配置的真实默认模型导入 1 份真实文本 PDF 和 1 份 Word（若可用），完成 20 题基线（术语、错误码、步骤、跨章节各 5 题）人工评分；记录导航调用数与耗时。
- 可选视觉模型 caption 一轮；外部 API 场景核对只上传图片；本地 Ollama/vLLM 场景核对需填占位 Key 的说明可执行。
- 发布单文件包在干净机器启动、导入、问答、重建索引、删除文档。

### 14.4 验收指标建议

- 20 题真实问题基线（术语查询、错误码查询、步骤查询、跨章节查询各约 5 题）中：术语/错误码的检索来源命中率、引用正确率相对团队冻结的初始基线达到约定阈值；操作步骤题答案顺序完整、关键步骤未缺失、未把子块当证据。
- 每个有依据的回答都带 `KnowledgeQaSource` 列表：PDF 可见页码（或页码范围），Word 可见章节路径；正文 `[n]` 与来源卡片编号一致；来源截图可以在展开后看到（若存在且未被删除）。
- 零命中问题返回固定拒答且不调用生成模型（可由夹具断言）；资料不足/矛盾场景由模型按指令明确说明，不编造参数、步骤、错误码含义。
- 扫描件/无文本层 PDF 明确报错、消息带页码、不 OCR、不静默跳过、不进入候选文档。
- 版本冲突有确认，检索只命中活动版本；同 SHA 重复不会新增文档。
- `json` 基础层可以直接查看 `tree.json` / `chunks.json` / `images.json` 并用于重建；启用 `sqlite` 的元数据/树读取与 JSON 结果一致；切换模式后索引可重建；`sqlite_bm25` 的文档级初筛可收敛候选且关闭时无 `docs_fts`。
- 相对基线，QA 开启时普通工具集确实不参与；关闭后原工具、系统提示词、会话等行为回归通过（按 DESIGN.md §13 既有冒烟项）。
- Release 构建 0 错误；发布单文件包含 SQLite 原生库与（若启用）PDFium；依赖许可清单无 AGPL、无 Python 运行时。
- 性能：`sqlite` 模式相比纯 JSON 的查询延迟、BM25 对候选文档数的收敛效果有实测记录（而非只凭设计假设）；导航 LLM 调用量/耗时有埋点数据，确认不超预算。

### 14.5 知识库应用模式增量实施与验收（待实现）

本节对应 §9.8 的增量设计，不改变上面已实现的 `fixed_pipeline` 基线。建议按三个阶段推进：

1. **P6 模式骨架与配置**：`ApplicationMode` 配置/校验/Clone/设置保存；`IKnowledgeQaMode`、`KnowledgeQaModeRegistry`、`KnowledgeQaModeBase`；把现有 `AgentFactory`/`AgentService` 的 QA 分支重构进 `FixedPipelineQaMode`，确保默认配置与现有全部测试零回归；`AgentRuntime` 持有模式实例。
2. **P7 `conversational`**：`ConversationQaState` 与 `ConversationDocument.QaState` 持久化；`QaQueryPlanner`（结构化 JSON + 确定性回退）；上一轮证据引用恢复；有界补充检索与证据账本；澄清/零命中进入宿主历史；设置页应用模式下拉与状态展示。
3. **P8 `tool_calling`**：`knowledge_query` 只读 `AITool`、参数校验与调用上限；通用工具集/确认包装接入；`EvidenceLedger` 与增量 `QaSources`；知识库工具结果在 `SessionJson` 中脱敏；工具模式零命中/错误结果与调试记录。

验收用例至少包括：

- **模式选择与兼容**：旧 `settings.json` 无 `ApplicationMode` 时继承默认 `fixed_pipeline`；非法值不落盘、不静默回退；修改模型/工具后保存不丢 `ApplicationMode` 及模式二/三字段；模式一全部现有测试通过。
- **模式二多轮**：连续追问的查询重写命中预期章节；上一轮证据按引用恢复且文档删除时安全降级；补充检索达到上限停止；零命中/澄清进入模型历史但证据全文不进入 `SessionJson`；未命中仍不调用生成（澄清分支除外）；`ConversationDocument` 旧版本无 `QaState` 可正常加载。
- **模式三工具**：启用通用工具时 Agent 工具列表包含通用工具与 `knowledge_query`；模型多次调用知识库工具时来源去重、编号连续、`QaSources` 增量/最终一致；超过调用上限工具返回明确提示；无命中返回工具结果而非固定拒答；`SessionJson` 不含父块证据全文/图片字节；普通工具确认逻辑不回归。
- **模式切换**：在三种模式与普通模式间切换，UI 历史消息保留；会话恢复失败按降级新会话处理且不丢用户消息、不崩溃；模式三的工具历史恢复到模式一/二时不污染证据注入。
- **配置/UI/构建**：`SettingsWindow` 下拉框与提示能正常构造；`dotnet build -c Release` 0 错误；新增测试全部通过。

---

## 15. 风险与注意事项

1. **设置保存丢失新配置（最高优先级工程风险）**：`SettingsViewModel.SaveAsync` 新建 `AppSettings`；漏掉 `KnowledgeQa` 会导致用户改一次模型就把所有知识库配置重置。必须以 §6.3 + 测试 A 强制回归。`AppSettings.Clone` 漏复制也会在运行时丢配置。
2. **MAF API 版本耦合**：本稿按 1.29.0 程序集核对（`TextSearchProvider` sealed、`TextSearchProviderOptions.TextSearchBehavior.BeforeAIInvoke`、嵌套 `TextSearchResult`、`AsAIAgent(options)`）。升级 MAF / M.E.AI 或 OpenAI SDK 时必须重跑 P0 spike、Provider 注入与会话历史过滤回归；所有上下文提供者相关代码集中在一个工厂，禁止散落各调用点。**不要依赖默认 `InMemoryChatHistoryProvider` 的“临时注入”假设**——1.29.0 实测会把注入消息写入 `SessionJson` 并累积。
3. **默认模型能力与调用成本**：导航、生成与入库树生成共用默认模型。一次提问的导航调用上限约 `1 + 候选文档数 × 深度`，默认 3 份 × 4 层就可能达到 12 次额外 LLM 调用；必须设深度/候选/节点上限、用 `answerNodes` 提前结束、记录调用数与耗时。推理模型会被 `ModelCapabilities` 去掉 temperature，不要绕过它。
4. **本地模型的配置细节**：现有 `OpenAiProtocolChatClientFactory` 要求非空 API Key；Ollama/vLLM 要填占位 Key 并配置正确 `/v1` BaseUrl。使用云端默认模型时，问题、证据、文档片段会出网，不能宣称“全部数据不出内网”；私有化部署需显式选择本地 provider。
5. **Word 无真实页码**：OpenXML 没有布局引擎，`locatorKind=paragraph` 与“段落 a–b”只是内部定位；界面引用只承诺章节路径。若强行承诺 Word 页码会误导用户。Word 图片必须按关系定位章节，不能仅扫 `word/media`。
6. **扫描件与解析边界**：只做文本层 PDF；混合扫描页、加密 PDF、复杂双栏阅读顺序、损坏文件等都会成为失败/降级场景。检测阈值（默认 20 字符/页）需用真实样本校准；任何失败都不能静默变成“成功但缺页”的索引。Docnet 页面渲染不解决 OCR（渲染出的是位图，文本层仍需另行 OCR，而一期不做 OCR），只用于补充页面级截图。
7. **父块体积与上下文预算**：只有叶子父块会被注入；内部节点的整棵子树父块（可能很大）只保留在存储中、不参与注入。超长叶子在入库后处理时转为内部节点并拆出合成叶子子节点，保证每个叶子父块 ≤ `MaxParentChunkChars`；导航提示带 `charCount`、优先选具体叶子。总注入受 `MaxEvidenceChars` 限制，超出的低排名命中整块跳过；**不能直接截断父块**导致步骤缺失。TopK、深度、节点数、两个上限常量都可能影响延迟与答案质量，需要基线调参；坏数据导致没有任何完整父块可注入时固定拒答，不返回残章。
8. **树导航幻觉/格式错误**：模型可能给出不存在的 nodeId、空选择、非法 JSON。程序必须做 ID 白名单校验、去重、重试与词面回退；`reason` 只作诊断，不能替代原文证据。树生成节点 ID/路径由程序生成，避免模型自造。
9. **JSON / SQLite 一致性**：两者不能共享同一事务。以 JSON 为事实来源，catalog 的 `ready` 只在所有启用派生层成功后置位；任何中途失败保留 JSON、标记 failed、可重建。SQLite 重建/切换期间读路径回退 JSON 或等待完成，不能读半套索引。删除需四类数据（JSON/图片/源/SQLite/FTS/catalog）最终一致。
10. **BM25 中文分词与查询安全**：`unicode61` 不会自动把中文切成词；必须索引/查询同一应用层 tokenizer，否则中文 BM25 形同虚设。用户原文绝不进入 `MATCH`；`docs_fts.doc_id` 与 `is_active=1` 过滤/取消活动版本要写入回归测试；FTS5 未编译时要清晰失败。
11. **VLM caption 合规与稳定性**：外部 VLM 只应上传图片，但云端模型会把图片发到外部服务；涉密手动关闭或本地模型。caption 提示不推测操作后果、不编造看不清的文字；caption 失败不阻断入库，但评测时不能把无 caption 当成有依据。`CaptionModel` 必须真实支持视觉输入，现有 `ModelConfig` 没有视觉能力标志，需实测/记录。
12. **引用持久化与文件生命周期**：来源只存元数据（不存父块全文）；删除文档/图片后旧会话的来源卡片可能指向不存在的文件，必须显示占位而非崩溃；`SessionJson` 不应含证据全文（须配 §9.5 的过滤式历史提供者，默认行为不满足）。`QaSources` 在流式结束/取消时的时序要按现有 `Progress<T>` 确保挂到正确助手消息（取消不挂半截来源）。
13. **全局模式切换的体验风险**：QA 模式会替换系统提示词、卸载工具，且所有会话生效；用户从普通模式切过来可能惊讶。UI 必须在设置和状态区明示，切回普通模式恢复原配置；切换时沿用会话导出/重建/恢复流程，恢复失败按现有降级保留消息。
14. **依赖与发布**：Sqlite 原生库 `e_sqlite3` 与 Docnet 的 PDFium 原生库必须随单文件发布并在干净机器验证；PdfPig/OpenXML 的锁版本和许可证登记；禁止引入 AGPL 组件或 Python 运行时。Docnet 仅在 `RenderPageImages=true` 才加载，但原生库仍在包内，需评估体积。
15. **测试与声明**：上述基线验证已实现并有测试；§9.8 三种应用模式（除已实现的 `fixed_pipeline` 外）及 §14.5 仍为计划，尚无完整实现与测试。最终文档/README 不要把新增模式写成“已实现”；每一步以可复现夹具与 Release 构建为准。
16. **模式切换与会话兼容**：三种模式的 Agent 构造、工具列表、历史形状不同（模式三含工具消息、模式二含 `QaState`）。切换模式必须保留 UI 消息；`DeserializeSessionAsync` 失败时只能降级新会话，不能丢用户消息或把旧模式证据/工具结果误当新模式证据。`QaState` 与 `Sources` 要向后兼容旧会话。
17. **模式二成本、延迟与上下文陈旧**：查询规划与补充检索会增加读取模型调用；必须用读取模型、设置补充轮数/历史轮数上限、低延迟快路径，并记录调用量。活动文档/旧证据引用不能无限沿用；主题切换、文档删除/禁用、模式切换后必须清理或降级，避免检索被旧上下文锁死或引用失效节点。
18. **模式三证据弱化与工具污染**：`tool_calling` 允许通用工具和模型知识，可能绕过知识库编造回答，必须通过设置页/徽标明示语义差异，并用工具指引尽量引导调用 `knowledge_query`；同时要限制知识库/总工具调用轮次防死循环，且验证 1.29.0 下工具调用/结果的会话存储过滤（与 §9.5 同类 P0 验证），确保父块全文不落入 `SessionJson`。

---

## 16. 小结

本方案把文档知识库问答落到当前 RackAgent 的真实结构上：

- **同一个进程、同一套模型配置**：WPF 宿主内新增 `KnowledgeQa` 模块，复用 `IChatClientFactory` 与全局默认模型；导航与生成共用模型与 `IChatClient`。私有化时把现有提供商指向本地 OpenAI 兼容服务即可。
- **一个开关、普通模式 + 三种知识库应用模式**：`KnowledgeQa.Enabled` 默认关闭；关闭时普通对话、工具、提示词零回归。打开后通过 `ApplicationMode` 选择 Strategy 实现：`fixed_pipeline`（当前实现，零回归的固定单次预检→注入→生成）、`conversational`（多轮查询理解、证据复用、有界补充检索与澄清，仍严格证据约束）、`tool_calling`（通用工具调用，知识库查询作为一个只读工具，证据约束较弱但更灵活）。模式一/二继续由 `KnowledgeQaRetriever` + `TextSearchProvider(BeforeAIInvoke)` 注入 + 过滤式 `ChatHistoryProvider`（证据不落会话）→ 生成 → 结构化来源。
- **证据链完整**：PageIndex 风格树导航返回完整父块，caption 在切块前并入正文；来源卡片、PDF 页码/Word 章节路径与截图缩略图沿 `AgentStreamEvent → ChatMessageViewModel → PersistedMessage` 持久化；无证据不调用生成模型。
- **存储稳妥可审计、可随包发布**：`<exe 所在目录>\knowledge` 下 JSON 是唯一事实来源；SQLite 与 FTS5 是可重建派生层，用一个 `StorageType` 控制三层；BM25 仅做文档级初筛、默认关闭、中文分词在应用层安全完成。知识库根与 `AppDataPaths.Root` 解耦，处理完成的目录可与 exe 一起发布。
- **工程细节按代码落实**：新增配置必须同步 `AppSettings.Clone` / `SettingsStore` / `SettingsViewModel.SaveAsync`；MAF 1.29.0 的真实 API 为 sealed `TextSearchProvider`、`TextSearchProviderOptions.TextSearchBehavior.BeforeAIInvoke`、嵌套结果类型、`AsAIAgent(ChatClientAgentOptions)`；Word 不虚构页码；`docs_fts` 含 `doc_id`；不把 `temperature=0.1` 强加给不接受它的模型。

本稿为设计依据，已按 §14 的里程碑、验证与验收实施，并在文首更新实现状态（2027-01-02）；§9.8 的三种知识库应用模式（其中 `fixed_pipeline` 为现有实现）与 §14.5 增量计划待实现，后续增量功能与验收数据可在实现状态或 `DESIGN.md` 中继续补充。
