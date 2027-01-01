using System.Diagnostics;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace RackAgent.Services;

/// <summary>
/// 界面状态存储（<c>%AppData%\RackAgent\ui-state.json</c>），目前只有侧栏折叠状态。
/// 与 <c>AppSettings</c> 分开：设置页保存时会重建整个 <c>AppSettings</c>，混进去会被表单覆盖。
/// </summary>
/// <remarks>
/// 构造函数读取一次文件；setter 变更后立即原子落盘（<c>.tmp</c> → <c>File.Move(overwrite: true)</c>）。
/// 任何 IO / 解析异常都被吞掉并记 <see cref="Debug.WriteLine(string)"/>，不影响界面。
/// </remarks>
public sealed class UiStateStore : IUiStateStore
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly object _gate = new();
    private UiState _state;

    public UiStateStore()
    {
        FilePath = Path.Combine(AppDataPaths.Root, "ui-state.json");
        _state = Load();
    }

    /// <summary>状态文件路径（排障用）。</summary>
    public string FilePath { get; }

    /// <inheritdoc />
    public bool IsSidebarCollapsed
    {
        get
        {
            lock (_gate)
            {
                return _state.IsSidebarCollapsed;
            }
        }
        set
        {
            lock (_gate)
            {
                if (_state.IsSidebarCollapsed == value)
                {
                    return;
                }

                _state.IsSidebarCollapsed = value;
                Save(_state);
            }
        }
    }

    private UiState Load()
    {
        try
        {
            if (!File.Exists(FilePath))
            {
                return new UiState();
            }

            var json = File.ReadAllText(FilePath);
            return JsonSerializer.Deserialize<UiState>(json, SerializerOptions) ?? new UiState();
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[UiStateStore] 读取界面状态失败：{ex.Message}");
            return new UiState();
        }
    }

    private void Save(UiState state)
    {
        try
        {
            var directory = Path.GetDirectoryName(FilePath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var json = JsonSerializer.Serialize(state, SerializerOptions);
            var tempPath = FilePath + ".tmp";
            File.WriteAllText(tempPath, json);
            File.Move(tempPath, FilePath, overwrite: true);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[UiStateStore] 写入界面状态失败：{ex.Message}");
        }
    }

    /// <summary><c>ui-state.json</c> 的结构（设计 §4.1）。</summary>
    private sealed class UiState
    {
        public bool IsSidebarCollapsed { get; set; }
    }
}
