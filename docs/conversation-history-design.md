# 对话历史（多会话）设计

> 目标：把「只能保存一个当前对话」升级为「可列表、可切换、可重命名、可删除的多会话」。
>
> 状态：**已实现**（H1–H6）。验证：存储夹具 77 项、ViewModel 夹具 68 项、跨会话集成 6 项，全部通过。

---

## 1. 现状

| 项 | 现状 |
|---|---|
| 持久化 | 单文件 `%AppData%\RackAgent\conversation.json`，含 `Messages[]` + `SessionJson` + `UpdatedAt` |
| 入口 | 顶部「新对话」按钮：`ConversationStore.Clear()` + `AgentService.ResetSessionAsync()` |
| 会话状态 | `AgentService` 内存里持有单个 `_session` 与 `_lastSessionJson` |
| 保存时机 | 每轮对话结束（`MainViewModel.SendAsync` 的 finally）、`ExportSessionAsync` |
| 恢复 | 启动时 `conversation.json` → 消息列表 + `RestoreSessionAsync(snapshot.SessionJson)` |
| 限制 | DESIGN.md §14：「仅保存单一当前对话」 |

`IConversationStore` 目前只有 `Load / Save / Clear` 三个方法 —— 没有「多个」的概念。

---

## 2. 目标与非目标

**目标**

1. 会话列表：按最近活动倒序，显示标题 + 相对时间。
2. 新建 / 切换 / 重命名 / 删除。
3. 每个会话独立保存「消息记录 + Agent 会话状态」，切换后能继续上下文。
4. 标题自动从首条用户消息生成，可手动覆盖。
5. 旧单文件数据自动迁移，不丢。

**非目标（本期不做）**

- 搜索会话内容、置顶/归档、标签。
- 导出（Markdown / JSON）、导入。
- 跨设备同步。
- 会话内消息编辑、删除单条消息、重新生成。

---

## 3. 存储设计

### 3.1 目录布局

```
%AppData%\RackAgent\
├─ conversations\
│   ├─ index.json                    # 只有元数据，列表页只读它
│   ├─ 3f2a…c1.json                  # 单个会话：消息 + 会话状态
│   ├─ 8b7d…04.json
│   └─ trash\
│       └─ 91ac…7f.json              # 已删除会话（回收站），index 里保留 deletedAt
├─ ui-state.json                     # 侧栏展开/收起等界面状态
├─ conversation.json                 # 旧版单会话文件（迁移后改名 .bak）
├─ settings.json
└─ credentials.json
```

**为什么不放一个大文件**：会话状态（`SessionJson`）动辄几十 KB，几百个会话会让「保存一次」变成「重写几 MB」；拆文件后每次只写当前会话，列表页只读 `index.json`，损坏也只影响一个会话。

### 3.2 `index.json`

```jsonc
{
  "version": 1,
  "lastActiveId": "3f2a…c1",
  "conversations": [
    {
      "id": "3f2a…c1",
      "title": "帮我写个正则",           // 自动生成或用户改的
      "createdAt": "2026-12-11T20:31:00+08:00",
      "updatedAt": "2026-12-11T21:02:00+08:00",
      "messageCount": 12,
      "providerId": "ccs",               // 快照，仅用于列表副标题/诊断
      "modelId": "gpt-6.1-sol"
    }
  ]
}
```

- `id`：`Guid.NewGuid().ToString("N")`，同时是文件名。
- `version`：为将来结构变更留出迁移判据。
- `updatedAt` 语义：**最后一次对话活动**（消息条数变化时才刷新），而不是「最后一次落盘」。切换会话会写盘以持久化会话状态，但**不得**刷新 `updatedAt`、**不得**重排列表 —— 否则用户点一下列表，顺序就会跳动（2026-12-12 修复的缺陷）。

### 3.3 单个会话文件

```jsonc
{
  "id": "3f2a…c1",
  "version": 1,
  "messages": [ { "role": "user", "text": "…", "timestamp": "…" } ],
  "sessionJson": "{…}"      // AgentService 序列化出来的会话状态，可为 null
}
```

复用现有 `ConversationSnapshot` 的形状（加 `Id` / `Version` 字段），迁移成本最低。

### 3.4 写入策略

- 会话文件与 `index.json` 都是「写临时文件 → `File.Move(overwrite: true)`」的原子替换（沿用现有 `ConversationStore.Save` 的做法）。
- 顺序：**先写会话文件，再写 index**。中途崩溃最多导致 index 里的 `messageCount/updatedAt` 落后，不会丢会话。
- `index.json` 读失败 → 用会话目录里的文件重建（扫文件名 + 读每个文件的 messages 首条推断标题），并在日志里记一条。
- 保存失败不再静默：写日志 + 状态栏提示「会话保存失败」，避免用户以为已经存了。

### 3.5 回收站

删除不物理移除，而是移入 `conversations\trash\`：

1. `File.Move(conversations\<id>.json → trash\<id>.json)`；
2. index 里该条保留，写入 `deletedAt`（ISO 时间）；
3. 列表查询过滤 `deletedAt == null`；
4. **恢复**：文件移回 `conversations\`，清空 `deletedAt`；
5. **永久删除**：删文件 + 从 index 移除；
6. **自动清理**：启动时清除 `deletedAt` 超过 **30 天**的条目（连同文件）。

index 条目因此需要两个字段：`deletedAt`（可空）与既有的 `updatedAt`。

---

## 4. 服务层设计

### 4.1 新增接口

```csharp
public interface IConversationStore
{
    IReadOnlyList<ConversationSummary> List();          // 未删除，按 updatedAt 倒序
    IReadOnlyList<ConversationSummary> ListDeleted();   // 回收站，按 deletedAt 倒序
    string? LastActiveId { get; }

    ConversationDocument? Load(string id);
    ConversationDocument Create(string title);           // 生成 id、写文件、入 index
    void Save(ConversationDocument document);            // 写文件 + 更新 index 元数据
    void Rename(string id, string title);
    void Delete(string id);                              // 移入回收站
    void Restore(string id);                             // 从回收站恢复
    void Purge(string id);                               // 永久删除
    void PurgeExpiredTrash();                            // 启动时清理 > 30 天
    void SetActive(string id);
}
```

回收站与界面状态各由一个独立的小接口承担，避免把 UI 偏好混进 `AppSettings`（`SettingsViewModel` 每次保存都会重建整个 `AppSettings`，混进去会导致侧栏状态被表单覆盖）：

```csharp
public interface IUiStateStore
{
    bool IsSidebarCollapsed { get; set; }
}
```

`ui-state.json` 结构：`{ "isSidebarCollapsed": false }`。

- `ConversationSummary`：列表用的轻量元数据（对应 §3.2 的条目）。
- `ConversationDocument`：完整会话（`Id` / `Messages` / `SessionJson`）。
- 现有 `Load()/Save(snapshot)/Clear()` 被替换；`Clear()` 的语义由 `Delete(currentId)` 承担（不再物理删除）。

### 4.2 标题生成

```csharp
public static string BuildTitle(IReadOnlyList<PersistedMessage> messages)
{
    var first = messages.FirstOrDefault(m => m.Role == "user");
    if (first is null) return "新对话";

    var text = string.Join(' ', first.Text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    return text.Length <= 24 ? text : text[..24] + "…";
}
```

- 只在**首次**写入消息时生成；之后不再自动改（否则用户改过的标题会被覆盖）。
- 手动重命名写一个 `titleOverridden` 标记（放 index 条目里），自动逻辑据此让路。简化方案：标题非空且不等于「新对话」即视为已定，不再自动生成 —— 采用这个，少一个字段。

### 4.3 `AgentService` 的切换语义

现有 `AgentService` 只有单个 `_session`，切换会话需要三步，必须串行：

```
1) ExportSessionAsync()            → 把当前会话状态写回“旧”会话文件
2) RestoreSessionAsync(newId 的)   → 目标是空会话则 ResetSessionAsync()
3) 切换 MainViewModel.Messages 集合
```

**顺序不能反**：先导出再切换，否则旧会话丢失本轮上下文。

新增 `IAgentService.SwitchConversationAsync(string? sessionJson)`：内部完成 2)，与 1) 解耦，便于测试。

---

## 5. 视图模型改动

### 5.1 `MainViewModel`

| 成员 | 变化 |
|---|---|
| `Conversations` | 新增 `ObservableCollection<ConversationItemViewModel>` |
| `SelectedConversation` | 新增；setter 触发 `SwitchAsync` |
| `CurrentConversationId` | 新增字段 |
| `NewConversationCommand` | 改为「新建 + 选中」，不再 Clear 全部 |
| `RenameConversationCommand` / `DeleteConversationCommand` | 新增 |
| `SendAsync` | 结束时保存到**当前会话**而非全局单文件；若标题仍是「新对话」则用首条用户消息重生成 |
| `InitializeAsync` | 读 index → 填充列表 → 打开 `LastActiveId`（缺失则最近一条，仍无则新建） |

**忙碌时禁止切换**：`SelectedConversation` 的 setter 里，`IsBusy == true` 时先 `_cts.Cancel()` 并等待当前 `SendAsync` 退出（用 `TaskCompletionSource` 或直接禁用列表项）。实现取简单方案：**列表 `IsEnabled = !IsBusy`**，避免竞态。

### 5.2 `ConversationItemViewModel`

```csharp
public partial class ConversationItemViewModel : ObservableObject
{
    public string Id { get; }
    [ObservableProperty] private string title;
    [ObservableProperty] private DateTimeOffset updatedAt;
    public string TimeText => 相对时间（刚刚 / 5 分钟前 / 昨天 14:02 / 12-09）
}
```

---

## 6. 界面设计

左侧加固定宽度侧栏，主区域结构不变：

```
┌──────────────┬─────────────────────────────────────────────┐
│ [＋ 新对话]  │  RackAgent  [工具集 3 · 工具 10]   模型  设置 │
│              ├─────────────────────────────────────────────┤
│ ▌帮我写个正则 │                                             │
│   21:02      │              消息区（不变）                  │
│              │                                             │
│  翻译这段文档 │                                             │
│   昨天 14:02 │                                             │
│              │                                             │
│  周报提纲     ├─────────────────────────────────────────────┤
│   12-09      │  [输入框]                            [发送] │
│              ├─────────────────────────────────────────────┤
│              │ 状态栏（不变）                               │
└──────────────┴─────────────────────────────────────────────┘
```

- 侧栏宽 240px，`Border` + 浅底色 `#F8FAFC`，右侧 1px 分隔线。
- **可折叠**：标题栏最左侧加一个 `☰` 切换按钮。收起后侧栏 `Visibility=Collapsed`，消息区自动吃掉整宽；状态存 `ui-state.json`，下次启动保持。收起时「新对话」按钮移到标题栏（与「设置」并排），否则用户收起侧栏后无处新建。
- 列表项：标题（单行省略）+ 相对时间（11px 灰字）；选中态左侧 3px 蓝条 + 浅蓝底。
- 右键菜单：`重命名`（弹 `InputBox` 风格的轻量对话框）、`删除`（确认后**移入回收站**）。
- 侧栏底部一行 `回收站 (N)` 入口，点开是回收站视图：`恢复` / `永久删除` / `清空`，并显示「30 天后自动清理」。
- 顶部「新对话」按钮从主标题栏移到侧栏顶部（主标题栏保留工具计数、模型、设置）。
- 最小窗口宽度从 720 调到 860（侧栏展开时），收起后仍可缩回 720。

---

## 7. 迁移（旧单文件 → 会话目录）

`ConversationStore` 初始化时（只跑一次）：

1. 若 `conversation.json` 存在且 `conversations/index.json` 不存在：
   - 用文件最后写入时间作为 `createdAt/updatedAt`，生成 id，写 `conversations/<id>.json`；
   - 标题按 §4.2 从首条用户消息生成；
   - 写 index，`lastActiveId` 指向它。
2. 成功后把 `conversation.json` 改名为 `conversation.json.bak`（保留一个版本，不删除）。
3. 迁移失败（JSON 损坏）：跳过迁移，记日志，按「无历史」启动 —— 不能因为迁移失败导致应用起不来。

---

## 8. 边界与风险

| 场景 | 处理 |
|---|---|
| 会话状态与当前模型不兼容 | 沿用现有容错：`RestoreSessionAsync` 失败 → 新会话，但**消息记录保留**（提示「上下文已重置」） |
| 删除会话 | 移入回收站（§3.5），不立即物理删除；恢复后回到列表 |
| 删除当前会话 | 删除后选中列表下一条；列表空则自动新建 |
| 回收站膨胀 | 启动时清理 `deletedAt` 超过 30 天的条目；`清空` 按钮一次性永久删除 |
| 切换时正在生成 | 列表禁用（§5.1），工具栏保留「停止」 |
| 单个会话文件损坏 | `List()` 跳过该文件并在列表里不显示；不阻塞其他会话 |
| 会话数量膨胀 | 保留最近 **200** 个：自动删除最久未活动的（不提示）；总量 > 50 MB 时同样从最旧的删 |
| 超长会话渲染卡顿 | 现状是 `ItemsControl` 无虚拟化；本期先接受，超 500 条时提示「会话过长」并建议新建；后续可换 `ListBox` + 虚拟化 |
| 并发写同一文件 | 单进程单窗口，按串行 await 保证；不做文件锁 |

---

## 9. 测试方案

沿用现有分层：离线夹具 + 真实链路。

**L1（离线，`RackAgent.E2E` 夹具）**

1. 迁移：造一份旧 `conversation.json` → `List()` 得到 1 条、`Load(id)` 内容一致、`.bak` 存在。
2. CRUD：`Create` → `Rename` → `Save`（加消息）→ `Delete`，index 与文件同步。
3. 排序：更新 `updatedAt` 后顺序变化。
4. 标题：首条用户消息 > 24 字截断；无用户消息 → 「新对话」；已有非默认标题不被覆盖。
5. 损坏容错：写入一个非法 JSON 的会话文件 → `List()` 不抛异常且跳过它。
6. index 重建：删掉 `index.json` → `List()` 仍能从目录恢复。

**L2（ViewModel，`SettingsWindow` 同款 STA 构造法）**

7. `MainViewModel` 用假 store 初始化 → `Conversations` 数量正确、`SelectedConversation` 命中 `LastActiveId`。
8. 忙碌态：`IsBusy = true` 时列表 `IsEnabled == false`。

**L3（真实链路）**

9. 建两个会话，各发一轮 → 切换回来，上下文仍在（模型能引用上一轮内容）。
10. 重启应用 → 恢复到上次会话。
11. 删除当前会话 → 自动切到另一条，消息区正确。

---

## 10. 任务拆解

| # | 任务 | 产出 | 预估 |
|---|---|---|---|
| H1 | `ConversationSummary` / `ConversationDocument` 模型 + `IConversationStore` 新接口 + 文件存储实现（含原子写） | 存储层可测 | 0.5d |
| H2 | 迁移逻辑（旧单文件 → 目录）+ 损坏容错 + index 重建 | 老数据不丢 | 0.25d |
| H3 | `AgentService.SwitchConversationAsync` + `MainViewModel` 会话列表/新建/切换/重命名/删除 | 逻辑跑通 | 0.5d |
| H4 | `MainWindow.xaml` 侧栏 + 右键菜单 + 重命名/删除对话框 | UI 可用 | 0.5d |
| H5 | 回收站（移入/恢复/永久删除/自动清理）+ 侧栏折叠（`ui-state.json`） | 决策项落地 | 0.25d |
| H6 | 冒烟夹具与真实链路验证、DESIGN.md 更新 | 验证记录 | 0.25d |
| | **合计** | | **~2.25 人日** |

依赖顺序：H1 → H2 → H3 → H4 → H5 → H6（H2 可与 H3 并行）。

---

## 11. 已确认的决策

| # | 问题 | 决策 |
|---|---|---|
| 1 | 侧栏是否需要可折叠 | ✅ **要**。标题栏 `☰` 切换，状态存 `ui-state.json`，收起时「新对话」移到标题栏 |
| 2 | 删除是否走回收站 | ✅ **走回收站**。移入 `conversations\trash\`，支持恢复 / 永久删除 / 30 天自动清理 |
| 3 | 会话级模型覆盖 | ✅ **不做**。模型仍全局唯一；index 里只记 `modelId` 快照用于诊断 |

**已知遗留**：会话状态（`SessionJson`）与 provider/模型绑定，换模型后切换回来可能恢复失败（退化为新会话，消息保留）。如果将来要彻底解决，需要「会话级模型」——已被本期排除。

---

## 12. 存储选型：为什么仍是 JSON（记录 2026-12-12 讨论）

评估过 LiteDB 与 SQLite，结论是**继续用 JSON 文件**，理由与触发条件如下。

**放弃数据库的理由**

1. 六项数据库能力里，五项在 JSON 方案上已有足够替代：事务性由「先会话文件后 index」+ 原子替换覆盖；增量写由「每会话一文件」覆盖；列表查询只需按 updatedAt 排序（几百条内存排序即可）；单进程单窗口无并发需求；崩溃安全由 	mp → File.Move 保证。
2. 唯一数据库不可替代的能力是**全文搜索（FTS5）**，而 LiteDB 没有 FTS，只有扫描式 Contains。也就是说「为将来搜索留门」这个动机下，LiteDB 与 JSON 同样不满足，只有 SQLite 满足。
3. 数据可诊断性：本项目无服务器、无日志系统，排障依赖「直接看文件」。JSON 可读、可 diff、可让用户直接发过来。
4. 损坏爆炸半径：JSON 单文件损坏只影响一个会话；数据库单文件损坏可能整库打不开。

**若将来改选数据库**

- 需要跨会话全文搜索并排序 → **SQLite + FTS5**（Microsoft.Data.Sqlite），不要 LiteDB。
- 仅嫌代码麻烦 → LiteDB 可接受，但必须：拆「元数据 / 正文」两个集合（否则列表会反序列化全部 SessionJson）、启动备份保留 5 份、定期 Shrink()、提供 JSON 导出。

**升级触发条件**（满足任一条再考虑）

1. 需要跨会话全文搜索；
2. 会话数 > 2000 或单会话消息 > 5000；
3. 需要多窗口 / 多进程同时写；
4. 需要按会话聚合统计并按任意维度查询。

**更便宜的备选**：会话体积成为问题时，先对会话文件做 gzip（5~10× 压缩），而不是换存储层。