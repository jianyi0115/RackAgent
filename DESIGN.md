# RackAgent 设计文档

一个基于 **Microsoft Agent Framework** 的单体对话 Agent 桌面程序。支持可配置系统提示词、**按程序集划分的工具集**（可整组启停）、流式回复、对话历史持久化、Markdown 渲染、工具调用前人工确认。

---

## 1. 目标与范围

- 单进程、单可执行文件（WPF 桌面应用），无独立后端。
- 可配置**多个模型提供商与模型**、全局唯一默认模型、系统提示词、温度、最大 token、工具确认开关；Agent 始终使用默认模型。
- **一个 assembly = 一个工具集**；设置界面按工具集展示，可整组启用/禁用；默认工具集配置在源码中。
- 工具集可从配置追加（外部 dll），加载失败不影响启动。
- 流式输出、停止生成、新建会话。
- 对话历史持久化（消息 + 会话状态）；助手回复 Markdown 渲染；工具调用前人工确认。
- 兼容任意 OpenAI 协议服务（OpenAI / Azure OpenAI / Ollama / vLLM 等）。

不在本期范围：多会话管理、多 Agent 编排、向量库/RAG、工具级（单个函数）开关。

---

## 2. 技术栈

| 项 | 选择 | 版本 |
|---|---|---|
| 运行时 | .NET | `net10.0` / `net10.0-windows` |
| UI | WPF + MVVM | 内置 |
| MVVM | CommunityToolkit.Mvvm | 8.4.2 |
| Agent 框架 | Microsoft.Agents.AI | 1.29.0 (GA) |
| 模型客户端 | Microsoft.Extensions.AI.OpenAI | 11.1.0 |
| Markdown | Markdig | 1.6.0 |
| 宿主/DI/配置 | Microsoft.Extensions.Hosting / Configuration.Json | 10.0.16 |
| 密钥保护 | Windows DPAPI | 内置 |

---

## 3. 项目结构（多程序集）

```
RackAgent.sln（可选）
├─ RackAgent.Abstractions/          # 契约程序集：IToolProvider、ToolSetAttribute
├─ RackAgent.Tools.Time/            # 工具集 1（assembly）
├─ RackAgent.Tools.Math/            # 工具集 2
├─ RackAgent.Tools.File/            # 工具集 3
└─ RackAgent/                       # WPF 宿主
     ├─ App.xaml(.cs)             # 组合根：DI + 启动流程
     ├─ Models/                   # AppSettings、ToolSet*、ConversationSnapshot…
     ├─ Services/                 # 设置/密钥/会话/工具集/Agent 服务
     ├─ Rendering/                # Markdown → FlowDocument
     ├─ ViewModels/  Views/       # MVVM 与界面
     └─ appsettings.json          # 默认配置（含 ToolSets）
```

> 宿主与各工具集位于同级文件夹（`RackAgent/`、`RackAgent.Tools.*/`），由 `RackAgent.sln` 组织；宿主 `ProjectReference` 三个工具集，`ToolSetLoader` 运行时按名称加载。

---

## 4. 总体架构

```
 源码默认 ToolSetDefaults ─┐
 appsettings: ToolSets ────┼─▶ ToolSetCatalog.Resolve() ─▶ IReadOnlyList<ToolSetDefinition>
 用户 settings: ToolSets ──┘                                    │
                                                                ▼
                                                   ToolSetLoader.Load()
                                        （Assembly.Load / LoadFrom，扫描 IToolProvider）
                                                                ▼
                                              IReadOnlyList<ToolSetDescriptor>
                                                                ▼
                                                   ToolSetRegistry.Load()
                                                                ▼
  AgentFactory ◀── GetEnabledTools()（Enabled 且 Loaded 集合的并集）
       │
       └─ 按设置包 ConfirmingAIFunction（人工确认）→ AIAgent
```

---

## 5. 工具集模型

- **ToolSet = 一个程序集**；程序集内所有 `IToolProvider` 的工具属于同一集合。
- 启用/禁用粒度为**整组**；组内工具只读展示。

```csharp
// 配置/用户文件条目（Id 必填，其余可空=不覆盖）
public sealed class ToolSetConfig
{
    public required string Id { get; set; }
    public string? Assembly { get; set; }
    public string? DisplayName { get; set; }
    public string? Description { get; set; }
    public bool? Enabled { get; set; }               // 启用状态，存在每条 ToolSet 上
    public bool? RequireConfirmation { get; set; }   // 是否人工确认，存在每条 ToolSet 上
}

// 运行时描述
public sealed class ToolSetDescriptor
{
    public required string Id { get; init; }
    public string AssemblyName { get; init; }
    public string AssemblyLocation { get; init; }
    public string DisplayName { get; init; }
    public string Description { get; init; }
    public bool Enabled { get; set; }
    public bool RequireConfirmation { get; set; }
    public ToolSetStatus Status { get; init; }         // Loaded / Failed / Empty
    public string? Error { get; init; }
    public IReadOnlyList<ToolInfo> Tools { get; init; }
    public IReadOnlyList<AIFunction> Functions { get; init; }
}
```

**不再有独立的 `DisabledToolSets`**；启用状态与人工确认都直接存在每条 ToolSet 上（`Enabled` / `RequireConfirmation`）。

### 5.1 默认工具集（源码）

`Services/ToolSetDefaults.cs` 定义三组内置集合（Id/Assembly/显示名/描述/默认 `Enabled` 与 `RequireConfirmation`）。即使配置文件缺失，也保证内置工具可用。

### 5.2 配置合并（按 Id，后者覆盖）

1. `ToolSetDefaults`（源码）。
2. `appsettings.json` 的 `RackAgent:ToolSets`（覆盖字段、追加外部 dll）。
3. 用户 `settings.json` 的 `RackAgent:ToolSets`（运行时保存，每条只含 `Id + Enabled`）。
4. 结果按 Id 合并；用户文件仅覆盖 `Enabled`，`Assembly/DisplayName/Description` 以源码/配置为准。

`SettingsStore.Load` 负责“配置 ToolSets + 用户 ToolSets”的按 Id 合并；`ToolSetCatalog.Resolve` 再叠加源码默认。

---

## 6. 加载与发现

`ToolSetLoader` 按 `ToolSetDefinition`：

1. **解析程序集**
   - 纯名称 → `Assembly.Load(new AssemblyName(name))`（内置程序集随宿主发布）。
   - 路径（含 `.dll`）→ 相对 `AppContext.BaseDirectory` 解析，校验在应用目录内后 `Assembly.LoadFrom`；越界抛 `UnauthorizedAccessException`。
2. **扫描工具**：`GetTypes()` 中公开、非抽象、实现 `RackAgent.Abstractions.IToolProvider` 且有参构造的类型；实例化并 `CreateTools()`。
3. **元数据**：优先定义/配置的显示名与描述，其次程序集级 `[assembly: ToolSet(...)]`，最后程序集名。
4. **容错**：单集合异常（缺 dll、类型加载失败等）标记 `Failed + Error`，不中断启动；`ReflectionTypeLoadException` 尽量读取可用类型。

**契约程序集** `RackAgent.Abstractions` 承载 `IToolProvider` 与 `ToolSetAttribute`，外部插件引用它与同版本 `Microsoft.Extensions.AI`，在默认 ALC 中加载以保持类型标识一致。

**安全**：只加载显式声明的程序集（不盲扫目录）；外部路径限制在应用目录内；加载即执行代码，仅使用可信 dll。

---

## 7. 注册表与 Agent 构建

```csharp
public interface IToolSetRegistry
{
    IReadOnlyList<ToolSetDescriptor> ToolSets { get; }
    void Load(IEnumerable<ToolSetDescriptor> sets);
    void SetEnabled(string id, bool enabled);
    void SetRequireConfirmation(string id, bool requireConfirmation);
    IReadOnlyList<AIFunction> GetEnabledTools();   // 启用且 Loaded 集合的并集
    event EventHandler? Changed;
}
```

- `AgentFactory` 遍历启用且 Loaded 的集合：每个工具按**该集合的 `RequireConfirmation`** 决定是否包 `ConfirmingAIFunction`。
- 设置保存后：`registry.SetEnabled(...)` + `registry.SetRequireConfirmation(...)` 同步 → `AgentService.ApplySettingsAsync` 重建 Agent 并保留会话。
- 状态栏/头部：`工具集 N · 工具 M`（仅统计启用且加载成功的集合）。

---

## 8. 设置界面

设置窗口采用**标签页**布局：顶部「通用」「模型」「工具」三个标签页；底部固定保存/取消与状态提示。

**「通用」页**：系统提示词、温度、最大输出 Token——三项对所有模型**全局生效**。

**「模型」页**：

- **模型提供商**：卡片列表，`添加提供商` 新增内联卡片。每张卡片含：名称、Base URL、API Key（PasswordBox + 「已保存密钥」标记 + 清除）、模型行（可增删），以及 `删除提供商`。
- **默认模型**：两个联动下拉——先选「提供商」，再从该提供商的模型中选择「默认模型」；全局唯一，Agent 始终使用它。

**「工具」页**：工具集卡片（启用 / 调用确认开关、只读查看工具），与原先一致。

每张工具集卡片（两个 `ToggleButton` 开关）：

```
时间工具   [3 个工具]  已加载        RackAgent.Tools.Time
启用 [开关]        调用确认 [开关]
▸ 查看工具：get_current_time · 获取当前本地日期和时间 …
```

- `启用`：整组启用/禁用；`调用确认`：该组工具调用前是否需人工确认（默认：时间/数学关闭，文件开启）。
- 加载失败集合显示错误且开关禁用；展开只读查看组内工具。
- 保存：先校验（默认模型有效、各提供商名称/Base URL 合法、组内模型名非空且不重复、token>0）；写入各提供商 API Key（留空=不修改，删除的提供商清除其凭据）→ `ToolSets = [{ Id, Enabled, RequireConfirmation }...]` 写入用户设置 → 同步 Registry → **用默认模型重建 Agent**。
- API Key 按 `providerId` 经 DPAPI 加密存于 `credentials.json`；旧 `credential.dat` 首次加载时迁移到默认模型所属提供商。

---

## 9. 配置示例

`AppSettings`（用户设置与 `appsettings.json` 同构）：

```csharp
public sealed class AppSettings
{
    public ModelReference? DefaultModel { get; set; }            // 全局唯一默认
    public List<ModelProviderConfig> Providers { get; set; }     // 多个提供商
    public string SystemPrompt { get; set; }
    public float Temperature { get; set; }
    public int MaxOutputTokens { get; set; }
    public List<ToolSetConfig> ToolSets { get; set; }
}

public sealed class ModelProviderConfig
{
    public required string Id { get; set; }        // 稳定标识
    public string Name { get; set; }               // 显示名
    public string BaseUrl { get; set; }            // OpenAI 兼容端点
    public List<ModelConfig> Models { get; set; }  // 该提供商的模型
}

public sealed class ModelConfig { public required string Id { get; set; } public string? DisplayName { get; set; } }

public sealed class ModelReference { public string ProviderId { get; set; } public string ModelId { get; set; } }
```

`appsettings.json`：

```json
{
  "RackAgent": {
    "DefaultModel": { "ProviderId": "openai", "ModelId": "gpt-4o-mini" },
    "Providers": [
      {
        "Id": "openai",
        "Name": "OpenAI",
        "BaseUrl": "https://api.openai.com/v1",
        "Models": [ { "Id": "gpt-4o-mini" }, { "Id": "gpt-4o" } ]
      }
    ],
    "SystemPrompt": "你是一个乐于助人的中文 AI 助手。",
    "Temperature": 0.7,
    "MaxOutputTokens": 1024,
    "ToolSets": [
      { "Id": "RackAgent.Tools.Time", "Assembly": "RackAgent.Tools.Time", "DisplayName": "时间工具", "Enabled": true, "RequireConfirmation": false },
      { "Id": "RackAgent.Tools.Math", "Assembly": "RackAgent.Tools.Math", "Enabled": true, "RequireConfirmation": false },
      { "Id": "RackAgent.Tools.File", "Assembly": "RackAgent.Tools.File", "Enabled": true, "RequireConfirmation": true },
      { "Id": "custom.weather", "Assembly": "plugins/WeatherTools.dll", "DisplayName": "天气工具", "Enabled": false, "RequireConfirmation": true }
    ]
  }
}
```

用户设置（`%AppData%\RackAgent\settings.json`，保存后仅含新结构）：

```json
{
  "DefaultModel": { "ProviderId": "openai", "ModelId": "gpt-4o-mini" },
  "Providers": [
    { "Id": "openai", "Name": "OpenAI", "BaseUrl": "https://api.openai.com/v1", "Models": [ { "Id": "gpt-4o-mini" } ] }
  ],
  "SystemPrompt": "…",
  "Temperature": 0.7,
  "MaxOutputTokens": 1024,
  "ToolSets": [
    { "Id": "RackAgent.Tools.Time", "Enabled": true, "RequireConfirmation": false },
    { "Id": "RackAgent.Tools.File", "Enabled": false, "RequireConfirmation": true }
  ]
}
```

---

## 10. 内置工具集

| 程序集 | 工具 | 默认确认 |
|---|---|---|
| `RackAgent.Tools.Time` | `get_current_time`、`get_current_date`、`get_utc_time` | 关 |
| `RackAgent.Tools.Math` | `add`、`subtract`、`multiply`、`divide` | 关 |
| `RackAgent.Tools.File` | `get_workspace_path`、`list_files`、`read_text_file`（沙箱只读） | 开 |

外部工具集：新建类库引用 `RackAgent.Abstractions`，实现 `IToolProvider`，在配置中声明 `Assembly` 路径即可。

---

## 11. 其它功能（沿用）

- **流式**：`RunStreamingAsync`；进度回报文本/工具调用/工具结果。
- **持久化**：`%AppData%\RackAgent\conversation.json`（消息 + 会话 JSON，`SerializeSessionAsync`/`DeserializeSessionAsync`）。
- **Markdown**：Markdig → `FlowDocument`（`MarkdownFlowDocumentRenderer` + `MarkdownView`，100ms 防抖）。
- **按工具集确认**：每个工具集带 `RequireConfirmation`；`ConfirmingAIFunction : DelegatingAIFunction` → `ToolConfirmationService` → Yes/No 弹窗。
- **输入**：单个「发送/停止」按钮随 `IsBusy` 切换；Enter 发送，Shift+Enter 换行。
- **数据目录**：默认 `%AppData%\RackAgent`，可用 `RackAGENT_DATA_DIR` 覆盖（兼容旧 `GCA_AGENT_DATA_DIR`；测试隔离）。首次启动会从旧 `%AppData%\GcAgent` 复制 settings/credential/conversation。

---

## 12. 迁移

- 移除 `AppSettings.DisabledTools`（按工具）与全局 `RequireToolConfirmation`；改为 `ToolSets[].Enabled` 与 `ToolSets[].RequireConfirmation`（按集合）。
- **模型配置迁移**：旧扁平字段 `Provider/BaseUrl/Model` 在加载时若 `Providers` 为空，则合成一个 `Id=legacy` 的提供商与模型，设为默认模型，并把旧单 key（`credential.dat`）迁移到该 provider；新结构保存后不再写出旧字段。
- 项目与命名空间 `GcAgent` → `RackAgent`；工具集 Id/程序集名 → `RackAgent.Tools.*`；旧用户 `ToolSets` 的 `GcAgent.*` 前缀在加载时自动重映射，数据目录从 `%AppData%\GcAgent` 迁移到 `%AppData%\RackAgent`。
- 旧用户设置中的 `DisabledTools` 被忽略；内置三组默认启用。
- `ToolCatalog/AssemblyToolProvider/ToolRegistry` 由 `ToolSetDefaults/ToolSetCatalog/ToolSetLoader/ToolSetRegistry` 取代。
- 对话、密钥、确认、Markdown 不受影响。

---

## 13. 验证记录

- `dotnet build -c Release`：0 错误、0 警告。
  - 隔离冒烟（`RackAGENT_DATA_DIR` 指向临时目录）：
  - 默认解析 3 个工具集；加载状态均 `Loaded`，工具数 3/4/3 共 10；
  - 关闭文件工具集后可用工具 10 → 7；恢复后 10；
  - 每个工具集的 `RequireConfirmation` 默认（时间/数学关、文件开）与覆盖生效；`SetRequireConfirmation` 运行时联动；
  - 配置覆盖（`Enabled` / `RequireConfirmation`）与“配置 + 用户按 Id 合并”正确（用户只存 Id+Enabled+RequireConfirmation，配置新增集合保留）；
  - 工具调用 `add(2,3)=5`；确认拒绝/允许；
  - 会话序列化往返；对话持久化；Markdown 渲染；`SettingsWindow` XAML 运行时解析通过。
- GUI 冒烟：宿主输出含 `RackAgent.Abstractions.dll`、`RackAgent.Tools.*.dll`，应用正常启动。

---

## 14. 已知限制与后续

- ~~仅保存单一“当前对话”~~ → 已由多会话替代，见 §16。
- 会话 JSON 依赖 Provider，切换后可能回退为新会话（已容错）。
- 工具集粒度到程序集；单个函数不可单独开关。
- Markdown 未覆盖表格/任务列表等扩展。
- 工具确认为阻塞弹窗，无“本次全部允许”。

---

## 15. 提供商接入抽象与模型清单拉取

> 原计划接入 GitHub Models，但该服务已于 **2026-07-30 整体下线**（官方文档确认：playground、模型目录、推理 API、BYOK 全部停止）。因此本期保留通用能力、移除该类型，模型来源仍是任意 OpenAI 兼容服务。

**接入抽象**

- 新增 `IChatClientFactory`（`ProviderKind` → `IChatClient`）：`AgentFactory` 只负责解析默认模型与装配工具集，客户端构造与凭证/地址校验下沉到工厂。
- `OpenAiProtocolChatClientFactory` 基类承载「API Key + BaseUrl 校验 + `OpenAIClient` 构造」，两个子类只决定端点：`OpenAICompatibleChatClientFactory`（`/chat/completions`）与 `OpenAIResponsesChatClientFactory`（`/responses`）。
- 为什么两种都要：Copilot 的 GPT-6 / MAI 系列、OpenAI 新模型**只提供 Responses 端点**，对 `/chat/completions` 直接返回 `unsupported_api_for_model`；而 Ollama / vLLM 这类服务通常只有 Chat Completions。二者不可互相替代。
- `Responses` 相关 API 在当前 OpenAI / M.E.AI 版本仍标记 `[Experimental("OPENAI001")]`，在调用处局部 `#pragma` 压制并注明升级时需复评。
- `ModelProviderConfig.Kind` 存字符串（非枚举）：未知或历史取值（含已下线的 `github-models`）统一降级为 `openai-compatible`，避免整份设置反序列化失败、被 `catch` 吞掉后静默清空用户配置。

**模型能力与采样参数**

`ModelConfig` 增加 `MaxOutputTokens` / `SupportsTemperature` / `SupportsTools`。`ModelCapabilities` 按模型收敛 `ChatOptions`：推理/新一代模型自动去掉 `temperature`，否则上游直接 400（实测 Copilot 返回 `Unsupported parameter: 'temperature'`）。

判定规则（先剥离 `owner/` 前缀）：`o1` / `o3` / `o4` 系；以及 `gpt-<major>` 中主版本 **≥ 5** 的全部（`gpt-5.x`、`gpt-6.1-sol`、`gpt-6.2-astra`…）。`gpt-4.1` 及更早仍然接受 `temperature`。模型级 `MaxOutputTokens` 可覆盖全局。

**模型清单拉取（「获取模型」按钮）**

`IModelCatalogService` 调 `GET {base}/models`，宽松解析 `data` / `models` / 根数组，过滤 `embeddings`、`model_picker_enabled=false`、`supported_in_api=false`，回填输出上限与工具支持。兼容两种命名形状：OpenAI 的 `id` / `name`，以及 Codex 形状的 **`slug` / `display_name`**（CC Switch 本地路由即此形状）。地址拼接容忍结尾斜杠与已含 `/models` 的情况。

错误处理是本轮的重点修复项：

- 响应非 JSON（例如上游返回纯文本）不再冒泡 `JsonException`，而是报「该地址返回的不是 JSON（HTTP 200，URL）：内容片段」，并提示检查 Base URL；
- 401 / 403 / 404 / 429 分别映射为中文说明，且都带上请求地址，便于定位是哪个 Base URL 出的问题。

**兼容**

曾用 `github-models` 类型保存过的配置会自动降级为 OpenAI 兼容提供商（模型行保留），用户只需改 Base URL 或删除该提供商。

**验证**

- `dotnet build -c Release` 0 错误。
- 隔离冒烟 13 项通过（类型归一化含历史取值、旧设置兼容、降级迁移、保存回读、模型名启发式、能力收敛、错误文案、客户端构造、`/models` 解析与过滤、请求地址拼接、**非 JSON 响应可读报错**、401 映射、`SettingsWindow` XAML 构造）。
- 真实链路联调（CC Switch 4.0.52 本地路由 → Copilot Business）2 项通过：`/v1/models` 解析出 21 个模型（`slug` 形状）；`openai-responses` 通道流式对话返回正常文本。

Copilot 订阅的接入方式与三条可选路线（自建网关 / 官方 SDK / 内部接口）对比见 [docs/copilot-provider-design.md](docs/copilot-provider-design.md)。

---

## 16. 多会话与对话历史（已实现）

把「只能保存一个对话」升级为可列表、可切换、可重命名、可删除的多会话：

- 存储为 `conversations/index.json`（元数据）+ `conversations/<id>.json`（消息 + Agent 会话状态），列表页只读 index；旧 `conversation.json` 自动迁移并保留 `.bak`。
- 每个会话独立保存 `SessionJson`，切换时「先导出旧会话 → 再恢复目标会话」；恢复失败则退化为新会话但保留消息记录。
- 标题从首条用户消息自动生成（截断 24 字，可手动覆盖）；按最近活动倒序；保留最近 200 个。
- **删除走回收站**：移入 `conversations/trash/`，可恢复 / 永久删除，30 天自动清理。
- 左侧栏 240px、**可折叠**（`ui-state.json` 记住状态）；新建、列表、右键重命名/删除；生成中禁止切换。
- 模型仍全局唯一，不做会话级模型覆盖；index 只记录 `modelId` 快照用于诊断。
- 存储选型结论见设计稿 §12：仍用 JSON 文件，不引入 LiteDB/SQLite，并记录了升级触发条件。

**验证**

- `dotnet build -c Release -t:Rebuild`：0 错误（220 个警告全部是既有的 CS8632）。
- 存储夹具 77 项：CRUD/排序/标题截断/索引校验、回收站与过期清理、索引损坏重建、旧版（camelCase + PascalCase）迁移、`ui-state` 持久化。
- ViewModel 夹具：68 项，含「先存旧再切」时序、忙碌时拒绝切换、删除当前会话自动选下一条、真实存储跨层集成。
- 跨会话集成（真实 `ConversationStore` + 真实 `AgentService` + 桩服务）：会话 B 的请求不含 A 的消息；切回 A 后请求同时包含 A 的上一轮与本轮、不含 B；模拟重启后列表 2 条且 `LastActiveId` 正确、消息与 `SessionJson` 俱在、标题自动生成、删除进回收站。
- 列表顺序回归：仅切换（无新消息）不刷新 `UpdatedAt`、不改变顺序；有新消息后该会话才移到最前。`updatedAt` 的语义是「最后一次对话活动」，不是「最后一次落盘」。

完整设计（目录布局、接口、迁移、回收站、边界、测试、任务拆解）见 [docs/conversation-history-design.md](docs/conversation-history-design.md)。
