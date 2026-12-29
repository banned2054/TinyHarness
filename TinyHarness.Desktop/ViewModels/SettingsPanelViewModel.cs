using Avalonia;
using Avalonia.Styling;
using TinyHarness.Desktop.Models;
using TinyHarness.Desktop.Services;

namespace TinyHarness.Desktop.ViewModels;

/// <summary>
///     <para>
///         应用内居中设置面板：分区导航、加载与错误态、关闭请求；关闭只发事件，
///         由宿主（MainWindowViewModel）收起面板。权限与审核设置位于通用页；各设置模型分别保存对应可信配置。
///     </para>
///     <para>
///         The in-app centered settings panel: section navigation, loading and error states, and the close
///         request. Closing only raises an event for the host (MainWindowViewModel) to hide the panel;
///         permission and review settings appear on the general page, and each settings model saves its trusted config.
///     </para>
/// </summary>
public sealed class SettingsPanelViewModel : ObservableObject
{
    public StoreMaintenanceViewModel? Maintenance { get; internal set; }
    private SettingsSectionViewModel? _activeSection;
    private string                    _errorText = string.Empty;
    private bool                      _hasError;
    private bool                      _isLoading = true;

    public SettingsPanelViewModel(GeneralSettingsSectionViewModel  general, CatalogSettingsViewModel catalog,
                                  PermissionSettingsViewModel?     permissions    = null,
                                  NetworkSettingsViewModel?        network        = null,
                                  WindowsSandboxSettingsViewModel? windowsSandbox = null)
    {
        General        = general;
        Catalog        = catalog;
        Permissions    = permissions    ?? new PermissionSettingsViewModel(general.ConfigPath);
        Network        = network        ?? new NetworkSettingsViewModel(general.ConfigPath);
        WindowsSandbox = windowsSandbox ?? new WindowsSandboxSettingsViewModel(general.ConfigPath);
        SessionTitles  = new SessionTitleSettingsViewModel(general.ConfigPath);
        ImageAssistance = new ImageAssistanceSettingsViewModel(general.ConfigPath);
        Sections       = [General, Catalog, Network, WindowsSandbox];
        Catalog.ConfigSaved += baseline =>
        {
            ImageAssistance.AcceptBaseline(baseline);
            SessionTitles.AcceptBaseline(baseline);
            Network.AcceptBaseline(baseline);
            WindowsSandbox.AcceptBaseline(baseline);
            Permissions.AcceptBaseline(baseline);
        };
        Network.ConfigSaved += baseline =>
        {
            ImageAssistance.AcceptBaseline(baseline);
            SessionTitles.AcceptBaseline(baseline);
            Catalog.AcceptBaseline(baseline);
            WindowsSandbox.AcceptBaseline(baseline);
            Permissions.AcceptBaseline(baseline);
        };
        WindowsSandbox.ConfigSaved += baseline =>
        {
            ImageAssistance.AcceptBaseline(baseline);
            SessionTitles.AcceptBaseline(baseline);
            Catalog.AcceptBaseline(baseline);
            Network.AcceptBaseline(baseline);
            Permissions.AcceptBaseline(baseline);
        };
        Permissions.ConfigSaved += baseline =>
        {
            ImageAssistance.AcceptBaseline(baseline);
            SessionTitles.AcceptBaseline(baseline);
            Catalog.AcceptBaseline(baseline);
            Network.AcceptBaseline(baseline);
            WindowsSandbox.AcceptBaseline(baseline);
        };
        SessionTitles.ConfigSaved += baseline =>
        {
            ImageAssistance.AcceptBaseline(baseline);
            Catalog.AcceptBaseline(baseline);
            Network.AcceptBaseline(baseline);
            WindowsSandbox.AcceptBaseline(baseline);
            Permissions.AcceptBaseline(baseline);
        };
        ImageAssistance.ConfigSaved += baseline =>
        {
            SessionTitles.AcceptBaseline(baseline);
            Catalog.AcceptBaseline(baseline);
            Network.AcceptBaseline(baseline);
            WindowsSandbox.AcceptBaseline(baseline);
            Permissions.AcceptBaseline(baseline);
        };
        foreach (var section in Sections) section.SelectCommand = new RelayCommand(() => SelectSection(section));
        ActiveSection = General;
        // 关闭清理统一由宿主 FinishCloseOverlay / LeaveCurrentOverlay 执行一次，避免重复调用 PrepareClose。
        CloseCommand = new RelayCommand(() => CloseRequested?.Invoke(this, EventArgs.Empty));
        RetryCommand = new AsyncCommand(() => OpenAsync(), ShowError);
        DismissCommand = new RelayCommand(() =>
        {
            if (Catalog.IsModelPickerOpen) Catalog.Editor?.CloseModelPicker();
            else CloseCommand.Execute(null);
        });
    }

    public GeneralSettingsSectionViewModel General { get; }

    public CatalogSettingsViewModel        Catalog        { get; }
    public NetworkSettingsViewModel        Network        { get; }
    public WindowsSandboxSettingsViewModel WindowsSandbox { get; }
    public PermissionSettingsViewModel     Permissions    { get; }
    public SessionTitleSettingsViewModel   SessionTitles  { get; }
    public ImageAssistanceSettingsViewModel ImageAssistance { get; }

    public IReadOnlyList<SettingsSectionViewModel> Sections { get; }

    public RelayCommand CloseCommand { get; }

    public RelayCommand DismissCommand { get; }

    public AsyncCommand RetryCommand { get; }

    public SettingsSectionViewModel ActiveSection
    {
        get => _activeSection ?? General;
        private set
        {
            if (!SetProperty(ref _activeSection, value)) return;
            foreach (var section in Sections)
            {
                section.IsSelected = ReferenceEquals(section, value);
                section.IsActive   = ReferenceEquals(section, value);
            }
        }
    }

    public bool IsLoading
    {
        get => _isLoading;
        private set
        {
            if (SetProperty(ref _isLoading, value)) OnPropertyChanged(nameof(IsReady));
        }
    }

    public bool HasError
    {
        get => _hasError;
        private set
        {
            if (SetProperty(ref _hasError, value)) OnPropertyChanged(nameof(IsReady));
        }
    }

    public bool IsReady => !IsLoading && !HasError;

    public string ErrorText
    {
        get => _errorText;
        private set => SetProperty(ref _errorText, value);
    }

    /// <summary>
    ///     <para>关闭请求（关闭按钮、Esc 或遮罩点击触发）；宿主订阅后把面板置为不可见。</para>
    ///     <para>The host hides the panel when the close button, Escape key or mask requests closing.</para>
    /// </summary>
    public event EventHandler? CloseRequested;

    /// <summary>
    ///     <para>打开面板：重新读取目录并复位错误态；失败转入错误态等待重试，不抛出。</para>
    ///     <para>
    ///         Opens the panel by reloading the catalog and clearing errors; failures enter the error state for retry
    ///         instead of throwing.
    ///     </para>
    /// </summary>
    public async Task OpenAsync()
    {
        IsLoading = true;
        HasError  = false;
        try
        {
            await Catalog.LoadAsync();
            await Network.LoadAsync();
            await WindowsSandbox.LoadAsync();
            await Permissions.LoadAsync();
            await SessionTitles.LoadAsync();
            await ImageAssistance.LoadAsync();
        }
        catch (Exception exception)
        {
            ShowError(exception);
        }
        finally
        {
            IsLoading = false;
        }
    }

    /// <summary>
    ///     <para>切换分区；目录分区的展开卡与草稿由其自身在重载时处理，此处只切换可见性。</para>
    ///     <para>Switches section visibility; the catalog manages its open cards and drafts during reload.</para>
    /// </summary>
    public void SelectSection(SettingsSectionViewModel section)
    {
        if (ReferenceEquals(ActiveSection, section)) return;

        Catalog.Editor?.CloseModelPicker();
        ActiveSection = section;
    }

    /// <summary>
    ///     <para>清理设置面板的临时编辑状态（模型选择弹层与代理编辑），不触发关闭事件，供宿主切换面板时复用。</para>
    ///     <para>
    ///         Cleans up transient editing state (model picker and proxy edit) without raising CloseRequested, so the
    ///         host can reuse it when switching panels.
    ///     </para>
    /// </summary>
    internal int PrepareCloseCount { get; private set; }

    internal void PrepareClose()
    {
        PrepareCloseCount++;
        Catalog.Editor?.CloseModelPicker();
        Network.CancelProxyEditCommand.Execute(null);
    }

    private void ShowError(Exception exception)
    {
        ErrorText = $"设置加载失败：{exception.Message}";
        HasError  = true;
    }
}

/// <summary>
///     <para>设置分区导航项：标题固定，选中与激活状态由面板壳同步。</para>
///     <para>
///         A settings section navigation item: fixed title with selection and activation state synced by the panel
///         shell.
///     </para>
/// </summary>
public abstract class SettingsSectionViewModel : ObservableObject
{
    private bool _isActive;

    private bool _isSelected;
    protected SettingsSectionViewModel(string title) => Title = title;

    public string Title { get; }

    public RelayCommand? SelectCommand { get; internal set; }

    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }

    /// <summary>
    ///     <para>分区内容是否可见；与选中态分离，避免导航项样式依赖内容可见性。</para>
    ///     <para>Whether section content is visible, independently of navigation styling.</para>
    /// </summary>
    public bool IsActive
    {
        get => _isActive;
        set => SetProperty(ref _isActive, value);
    }
}

/// <summary>
///     <para>通用分区：主题选择、删除提示与配置目录入口。</para>
///     <para>The general section: theme selection, deletion confirmation and access to the config folder.</para>
/// </summary>
public sealed class GeneralSettingsSectionViewModel : SettingsSectionViewModel
{
    private string                _configFolderError                 = string.Empty;
    private ModelPickerStyleChoice _selectedModelPickerStyle;
    private bool                  _showArchivedSessionDeletionPrompt = true;
    private bool                  _showProjectDeletionPrompt         = true;

    public GeneralSettingsSectionViewModel(string configPath) : base("通用")
    {
        ConfigPath         = configPath;
        SelectLightCommand = new RelayCommand(() => SelectTheme(ThemeVariant.Light));
        SelectDarkCommand  = new RelayCommand(() => SelectTheme(ThemeVariant.Dark));
        ModelPickerStyleOptions =
        [
            new ModelPickerStyleChoice(ModelPickerStyle.CompactSlider, "紧凑滑块"),
            new ModelPickerStyleChoice(ModelPickerStyle.UnifiedPanel, "一体面板"),
            new ModelPickerStyleChoice(ModelPickerStyle.ClassicList, "经典列表")
        ];
        _selectedModelPickerStyle = ModelPickerStyleOptions[0];
        OpenConfigFolderCommand = new AsyncCommand(async () =>
        {
            ConfigFolderError = string.Empty;
            await WindowsConfigurationFolder.OpenAsync(ConfigPath);
        }, exception => ConfigFolderError = $"无法打开配置文件夹：{exception.Message}");
    }

    public IReadOnlyList<ModelPickerStyleChoice> ModelPickerStyleOptions { get; }

    /// <summary>
    ///     <para>输入区模型选择器弹层的展示样式。</para>
    ///     <para>The presentation style of the composer model picker popup.</para>
    /// </summary>
    public ModelPickerStyleChoice SelectedModelPickerStyle
    {
        get => _selectedModelPickerStyle;
        set
        {
            if (value is null || !SetProperty(ref _selectedModelPickerStyle, value)) return;
            ModelPickerStyleChanged?.Invoke(value.Style);
        }
    }

    public string ConfigPath { get; }

    public AsyncCommand OpenConfigFolderCommand { get; }

    public string ConfigFolderError
    {
        get => _configFolderError;
        private set
        {
            if (SetProperty(ref _configFolderError, value)) OnPropertyChanged(nameof(HasConfigFolderError));
        }
    }

    public bool HasConfigFolderError => ConfigFolderError.Length > 0;

    public RelayCommand SelectLightCommand { get; }

    public RelayCommand SelectDarkCommand { get; }

    /// <summary>
    ///     <para>删除项目时是否显示确认面板。</para>
    ///     <para>Whether to show a confirmation panel before deleting a project.</para>
    /// </summary>
    public bool ShowProjectDeletionPrompt
    {
        get => _showProjectDeletionPrompt;
        set
        {
            if (!SetProperty(ref _showProjectDeletionPrompt, value)) return;
            ProjectDeletionPromptChanged?.Invoke(value);
        }
    }

    /// <summary>
    ///     <para>删除归档会话时是否显示确认面板。</para>
    ///     <para>Whether to show a confirmation panel before deleting an archived session.</para>
    /// </summary>
    public bool ShowArchivedSessionDeletionPrompt
    {
        get => _showArchivedSessionDeletionPrompt;
        set
        {
            if (!SetProperty(ref _showArchivedSessionDeletionPrompt, value)) return;
            ArchivedSessionDeletionPromptChanged?.Invoke(value);
        }
    }

    // 主题由 Application 全局承担；不引入第二份状态，选中态即时读取当前生效变体。
    public bool IsLightSelected => Application.Current?.ActualThemeVariant != ThemeVariant.Dark;

    public bool IsDarkSelected => Application.Current?.ActualThemeVariant == ThemeVariant.Dark;

    /// <summary>
    ///     <para>项目删除提示设置变更；宿主负责更新并保存桌面偏好。</para>
    ///     <para>Raised when project-deletion confirmation changes so the host can update and save desktop preferences.</para>
    /// </summary>
    public event Action<bool>? ProjectDeletionPromptChanged;

    /// <summary>
    ///     <para>归档会话删除提示设置变更；宿主负责更新并保存桌面偏好。</para>
    ///     <para>Raised when archived-session deletion confirmation changes so the host can save desktop preferences.</para>
    /// </summary>
    public event Action<bool>? ArchivedSessionDeletionPromptChanged;

    /// <summary>
    ///     <para>应用已加载的项目删除提示偏好，不触发保存回调。</para>
    ///     <para>Applies the loaded project-deletion preference without raising the save callback.</para>
    /// </summary>
    internal void ApplyProjectDeletionPromptPreference(bool showPrompt) =>
        SetProperty(ref _showProjectDeletionPrompt, showPrompt, nameof(ShowProjectDeletionPrompt));

    /// <summary>
    ///     <para>应用已加载的归档会话删除提示偏好，不触发保存回调。</para>
    ///     <para>Applies the loaded archived-session deletion preference without raising the save callback.</para>
    /// </summary>
    internal void ApplyArchivedSessionDeletionPromptPreference(bool showPrompt) =>
        SetProperty(ref _showArchivedSessionDeletionPrompt, showPrompt, nameof(ShowArchivedSessionDeletionPrompt));

    /// <summary>
    ///     <para>模型选择器样式变更；宿主负责更新各会话视图并保存桌面偏好。</para>
    ///     <para>Raised when the model picker style changes so the host can update sessions and save preferences.</para>
    /// </summary>
    public event Action<ModelPickerStyle>? ModelPickerStyleChanged;

    /// <summary>
    ///     <para>应用已加载的模型选择器样式偏好，不触发保存回调。</para>
    ///     <para>Applies the loaded model picker style preference without raising the save callback.</para>
    /// </summary>
    internal void ApplyModelPickerStylePreference(ModelPickerStyle style)
    {
        var choice = ModelPickerStyleOptions.FirstOrDefault(option => option.Style == style) ??
                     ModelPickerStyleOptions[0];
        SetProperty(ref _selectedModelPickerStyle, choice, nameof(SelectedModelPickerStyle));
    }

    private void SelectTheme(ThemeVariant variant)
    {
        if (Application.Current is { } application) application.RequestedThemeVariant = variant;
        OnPropertyChanged(nameof(IsLightSelected));
        OnPropertyChanged(nameof(IsDarkSelected));
    }
}

/// <summary>模型选择器样式选项。A model picker style option.</summary>
public sealed record ModelPickerStyleChoice(ModelPickerStyle Style, string Label)
{
    public override string ToString() => Label;
}
