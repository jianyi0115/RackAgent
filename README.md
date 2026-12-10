# RackAgent

基于 Microsoft Agent Framework 的单体对话 Agent 桌面程序（WPF / .NET 10）。支持可配置系统提示词、按程序集划分的工具集（整组启停 + 每组独立的调用确认）、流式回复、对话历史持久化、Markdown 渲染。

## 环境要求

- Windows 10/11
- .NET 10 SDK（`dotnet --version` >= 10）

## 运行

```powershell
dotnet run --project .\RackAgent\RackAgent.csproj
```

首次运行未配置 API Key 时仍会启动，点击右上角 **设置** 配置：

| 项 | 说明 |
|---|---|
| 系统提示词 | Agent 的 instructions |
| Base URL | OpenAI 兼容端点，如 `https://api.openai.com/v1` |
| 模型名称 | 例如 `gpt-4o-mini` |
| 温度 / 最大输出 Token | 推理参数 |
| 工具集 | 按程序集展示；每个工具集分别控制「启用」与「调用确认」；展开查看组内工具 |
| API Key | DPAPI 加密保存，留空表示不修改 |

保存后自动重建 Agent 并保留对话上下文。

> 也可用环境变量 `RackAGENT_API_KEY` 提供密钥（优先级最高；兼容旧 `GCA_AGENT_API_KEY`）。

## 项目结构（一个 assembly = 一个工具集）

| 项目 | 说明 |
|---|---|
| `RackAgent` | WPF 宿主 |
| `RackAgent.Abstractions` | 工具契约：`IToolProvider`、`ToolSetAttribute` |
| `RackAgent.Tools.Time` / `.Math` / `.File` | 内置工具集 |

默认工具集在源码 `Services/ToolSetDefaults.cs` 定义；`appsettings.json` 与用户设置可覆盖/追加。外部工具集：新建类库引用 `RackAgent.Abstractions` 实现 `IToolProvider`，在配置 `ToolSets.Assembly` 声明 dll 路径。

## 内置工具集

- 时间：`get_current_time`、`get_current_date`、`get_utc_time`
- 数学：`add`、`subtract`、`multiply`、`divide`
- 文件（只读沙箱 `Documents\RackAgentWorkspace`）：`get_workspace_path`、`list_files`、`read_text_file`

## 功能

- **工具集管理**：设置界面按工具集（程序集）展示，整组启用/禁用，并可对每个工具集单独开启「调用确认」；展开查看已注册工具。
- **对话历史持久化**：消息与会话状态保存到 `%AppData%\RackAgent\conversation.json`，重启恢复（含模型上下文）。
- **Markdown 渲染**：助手回复在流式结束后渲染为富文本。
- **按工具集人工确认**：每个工具集可单独开启，调用前弹窗展示工具名与参数；拒绝则不执行。
- **输入体验**：单个「发送/停止」按钮随状态切换；Enter 发送，Shift+Enter 换行。

## 数据文件

- 配置：`appsettings.json`（默认）+ `%AppData%\RackAgent\settings.json`（用户覆盖）
- 密钥：`%AppData%\RackAgent\credential.dat`（DPAPI 加密）
- 对话：`%AppData%\RackAgent\conversation.json`

> 数据目录可用环境变量 `RackAGENT_DATA_DIR` 覆盖（兼容旧 `GCA_AGENT_DATA_DIR`；便于测试隔离）。首次启动会从旧 `%AppData%\GcAgent` 复制 settings/credential/conversation。

## 发布单文件

```powershell
dotnet publish .\RackAgent\RackAgent.csproj -c Release -r win-x64 --self-contained true `
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true
```

详细设计见 [DESIGN.md](DESIGN.md)。
