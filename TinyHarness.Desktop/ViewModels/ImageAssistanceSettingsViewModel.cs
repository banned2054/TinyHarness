using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Services.ChatCompletions.Configuration;
using TinyHarness.Core.Services.Session;

namespace TinyHarness.Desktop.ViewModels;

/// <summary>
///     <para>编辑图片辅助设置，保留失效目标的身份并要求显式重新选择。</para>
///     <para>Edits image assistance settings, retaining an invalid target identity until an explicit replacement.</para>
/// </summary>
public sealed class ImageAssistanceSettingsViewModel : ObservableObject
{
    private readonly string _path;
    private readonly SettingsSaveQueue _saveQueue = new();
    private UserConfig _baseline = new();
    private ImageAssistanceModel? _target;
    private ImageAssistanceMcp? _mcpTarget;
    private McpToolChoice? _selectedTool;
    private string? _selectedMapping;
    private ImageAssistanceModelChoice? _selectedModel;
    private ImageAssistanceChoice<ImageAssistanceBackend> _selectedBackend;
    private ImageAssistanceChoice<ImageAssistanceTiming> _selectedTiming;
    private string? _configurationError;
    private string? _saveError;

    public ImageAssistanceSettingsViewModel(string path)
    {
        _path = path;
        _selectedBackend = Backends[0];
        _selectedTiming = Timings[0];
        SaveCommand = new AsyncCommand(SaveAsync, exception =>
        {
            _saveError = $"图片设置保存失败：{exception.Message}";
            RefreshNotice();
        })
        {
            Enabled = () => CanSave
        };
    }

    public IReadOnlyList<ImageAssistanceChoice<ImageAssistanceBackend>> Backends { get; } =
    [
        new(ImageAssistanceBackend.Disabled, "关闭"),
        new(ImageAssistanceBackend.Model, "指定视觉模型"),
        new(ImageAssistanceBackend.Mcp, "指定 MCP 工具")
    ];

    public IReadOnlyList<ImageAssistanceChoice<ImageAssistanceTiming>> Timings { get; } =
    [
        new(ImageAssistanceTiming.Auto, "自动"),
        new(ImageAssistanceTiming.OnDemand, "按需"),
        new(ImageAssistanceTiming.PreRead, "预读")
    ];

    public IReadOnlyList<ImageAssistanceModelChoice> Models { get; private set; } = [];

    public ImageAssistanceChoice<ImageAssistanceBackend> SelectedBackend
    {
        get => _selectedBackend;
        set
        {
            if (value is null || !SetProperty(ref _selectedBackend, value)) return;
            OnPropertyChanged(nameof(UsesVisionModel));
            OnPropertyChanged(nameof(UsesMcp));
            OnPropertyChanged(nameof(IsEnabled));
            RefreshNotice();
        }
    }

    public bool UsesVisionModel => SelectedBackend.Value == ImageAssistanceBackend.Model;
    public bool UsesMcp => SelectedBackend.Value == ImageAssistanceBackend.Mcp;
    public bool IsEnabled => UsesVisionModel || UsesMcp;
    private bool CanSave => SelectedBackend.Value switch
    {
        ImageAssistanceBackend.Disabled => true,
        ImageAssistanceBackend.Model => SelectedModel is not null,
        ImageAssistanceBackend.Mcp => SelectedTool is not null && SelectedMapping is not null,
        _ => false
    };

    public IReadOnlyList<McpToolChoice> Tools { get; private set; } = [];
    public IReadOnlyList<string> Mappings { get; } = ["image-v1", "images-v1"];

    public McpToolChoice? SelectedTool
    {
        get => _selectedTool;
        set
        {
            if (value is null || !Tools.Contains(value) || !SetProperty(ref _selectedTool, value)) return;
            _mcpTarget = new ImageAssistanceMcp(value.ServerId, value.Tool, SelectedMapping ?? string.Empty);
            RefreshNotice();
        }
    }

    public string? SelectedMapping
    {
        get => _selectedMapping;
        set
        {
            if (value is null || !Mappings.Contains(value) || !SetProperty(ref _selectedMapping, value)) return;
            RefreshNotice();
        }
    }

    public ImageAssistanceChoice<ImageAssistanceTiming> SelectedTiming
    {
        get => _selectedTiming;
        set
        {
            if (value is not null) SetProperty(ref _selectedTiming, value);
        }
    }

    public ImageAssistanceModelChoice? SelectedModel
    {
        get => _selectedModel;
        set
        {
            if (value is null || !Models.Contains(value) || !SetProperty(ref _selectedModel, value)) return;
            _target = value.Target;
            RefreshNotice();
        }
    }

    public string Notice => _saveError ?? (UsesMcp && SelectedTool is null
        ? _mcpTarget is { } mcp
            ? $"原工具 {mcp.ServerId} / {mcp.Tool} 不可用，请检查服务和允许清单或重新选择。"
            : _configurationError ?? "请选择已启用服务允许的工具。"
        : UsesMcp && SelectedMapping is null ? "请选择与工具声明一致的参数映射。"
        : UsesVisionModel && SelectedModel is null
        ? _target is { } target
            ? ExplainUnavailableTarget(target)
            : _configurationError ?? "请选择支持图片输入的模型。"
        : _configurationError ?? string.Empty);

    public bool HasNotice => Notice.Length > 0;
    public AsyncCommand SaveCommand { get; }
    public event Action<UserConfig>? ConfigSaved;

    internal Task LoadAsync() => _saveQueue.ExecuteAsync(async () =>
    {
        var baseline = await UserConfigStore.LoadAsync(_path, CancellationToken.None);
        var image = baseline.Settings?.Media?.Image ?? new ImageAssistanceSettings();
        _configurationError = image.ConfigurationError;
        _saveError = null;
        _target = image.Model;
        _mcpTarget = image.Mcp;
        _selectedMapping = Mappings.FirstOrDefault(mapping => mapping == image.Mcp?.Mapping);
        OnPropertyChanged(nameof(SelectedMapping));
        SelectedBackend = Backends.FirstOrDefault(choice => choice.Value == image.Backend) ?? Backends[0];
        SelectedTiming = Timings.FirstOrDefault(choice => choice.Value == image.Timing) ?? Timings[0];
        AcceptBaseline(baseline);
    });

    internal void AcceptBaseline(UserConfig baseline)
    {
        _baseline = baseline;
        Tools = (from server in baseline.Settings?.McpServers?.EnabledServers ?? []
                 from tool in server.AllowedTools
                 select new McpToolChoice(server.Id, tool)).ToArray();
        _selectedTool = Tools.FirstOrDefault(tool => tool.ServerId == _mcpTarget?.ServerId && tool.Tool == _mcpTarget.Tool);
        OnPropertyChanged(nameof(Tools));
        OnPropertyChanged(nameof(SelectedTool));
        Models = (from profile in baseline.Profiles
                  where ChatSessionHost.IsImageAssistanceEndpointUsable(profile.Endpoint)
                  from model in profile.Models
                  where model.SupportsImageInput
                  select new ImageAssistanceModelChoice(new ImageAssistanceModel(profile.Name, model.Id))).ToArray();
        _selectedModel = Models.FirstOrDefault(model => model.Target == _target);
        OnPropertyChanged(nameof(Models));
        OnPropertyChanged(nameof(SelectedModel));
        RefreshNotice();
    }

    private string ExplainUnavailableTarget(ImageAssistanceModel target)
    {
        var label = $"原视觉目标 {target.Profile} / {target.Id}";
        if (ModelCatalogLookup.FindByName(_baseline.Profiles, target.Profile, target.Id) is not { } entry ||
            !entry.Model.SupportsImageInput)
            return $"{label} 已不存在或已取消图片支持，请重新选择。";
        return string.IsNullOrWhiteSpace(entry.Profile.Endpoint)
            ? $"{label} 的供应商尚未配置 Endpoint，请配置后再试或重新选择。"
            : $"{label} 的供应商 Endpoint 无效，请修正后再试或重新选择。";
    }

    private Task SaveAsync() => _saveQueue.ExecuteAsync(async () =>
    {
        if (!CanSave) return;
        var image = new ImageAssistanceSettings
        {
            Backend = SelectedBackend.Value,
            Timing = IsEnabled ? SelectedTiming.Value : ImageAssistanceTiming.Auto,
            Model = UsesVisionModel ? SelectedModel?.Target : null,
            Mcp = UsesMcp && SelectedTool is { } tool
                ? new ImageAssistanceMcp(tool.ServerId, tool.Tool, SelectedMapping!)
                : null
        };
        var settings = _baseline.Settings ?? new UserConfigSettings();
        var candidate = _baseline with
        {
            Settings = settings with { Media = new MediaSettings { Image = image } }
        };
        await UserConfigStore.SaveAsync(_path, candidate, _baseline, CancellationToken.None);
        _baseline = candidate;
        _configurationError = null;
        _saveError = null;
        RefreshNotice();
        ConfigSaved?.Invoke(candidate);
    });

    private void RefreshNotice()
    {
        OnPropertyChanged(nameof(Notice));
        OnPropertyChanged(nameof(HasNotice));
        SaveCommand.RefreshCanExecute();
    }
}

public sealed record ImageAssistanceChoice<T>(T Value, string Label) where T : struct, Enum
{
    public override string ToString() => Label;
}

public sealed record McpToolChoice(string ServerId, string Tool)
{
    public override string ToString() => $"{ServerId} / {Tool}";
}

public sealed record ImageAssistanceModelChoice(ImageAssistanceModel Target)
{
    public string Label => $"{Target.Profile} / {Target.Id}";
}
