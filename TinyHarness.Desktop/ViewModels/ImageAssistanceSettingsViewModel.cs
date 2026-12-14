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
            Enabled = () => !UsesVisionModel || SelectedModel is not null
        };
    }

    public IReadOnlyList<ImageAssistanceChoice<ImageAssistanceBackend>> Backends { get; } =
    [
        new(ImageAssistanceBackend.Disabled, "关闭"),
        new(ImageAssistanceBackend.Model, "指定视觉模型")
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
            RefreshNotice();
        }
    }

    public bool UsesVisionModel => SelectedBackend.Value == ImageAssistanceBackend.Model;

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

    public string Notice => _saveError ?? (UsesVisionModel && SelectedModel is null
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
        SelectedBackend = Backends.FirstOrDefault(choice => choice.Value == image.Backend) ?? Backends[0];
        SelectedTiming = Timings.FirstOrDefault(choice => choice.Value == image.Timing) ?? Timings[0];
        AcceptBaseline(baseline);
    });

    internal void AcceptBaseline(UserConfig baseline)
    {
        _baseline = baseline;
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
        if (UsesVisionModel && SelectedModel is null) return;
        var image = UsesVisionModel
            ? new ImageAssistanceSettings
            {
                Backend = ImageAssistanceBackend.Model, Timing = SelectedTiming.Value, Model = SelectedModel?.Target
            }
            : new ImageAssistanceSettings();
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

public sealed record ImageAssistanceModelChoice(ImageAssistanceModel Target)
{
    public string Label => $"{Target.Profile} / {Target.Id}";
}
