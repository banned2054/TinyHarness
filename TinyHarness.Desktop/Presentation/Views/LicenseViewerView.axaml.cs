using System.ComponentModel;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Threading;
using TinyHarness.Desktop.Services;
using TinyHarness.Desktop.ViewModels;

namespace TinyHarness.Desktop.Presentation.Views;

/// <summary>
///     <para>
///         第三方开源声明查看器视图：标签切换、Ctrl+F 聚焦搜索、按匹配设置只读正文选区并滚动到可见位置、
///         复制全文与在资源管理器中定位本地文件。
///     </para>
///     <para>
///         Third-party notices viewer view: tab switching, Ctrl+F search focus, selecting and scrolling the read-only
///         body to matches, copying the full text, and revealing the local file in the file manager.
///     </para>
/// </summary>
public partial class LicenseViewerView : UserControl
{
    private bool                    _applyingSelection;
    private LicenseViewerViewModel? _loadedModel;
    private LicenseViewerViewModel? _subscribedModel;
    private CancellationTokenSource _lifetimeSource = new();

    public LicenseViewerView()
    {
        InitializeComponent();
        Loaded   += OnLoaded;
        Unloaded += OnUnloaded;
        DocumentBody.PropertyChanged += OnDocumentBodyPropertyChanged;
    }

    internal event EventHandler? BackRequested;
    internal event EventHandler? CloseRequested;

    internal bool ShowBackButton
    {
        get => BackButton.IsVisible;
        set => BackButton.IsVisible = value;
    }

    private LicenseViewerViewModel? Model => DataContext as LicenseViewerViewModel;

    /// <summary>
    ///     <para>挂载时为当前模型启动一次异步加载；复用视图切换新模型时由 OnDataContextChanged 重新加载。</para>
    ///     <para>Starts one asynchronous load for the current model on mount; reused views reload on DataContext change.</para>
    /// </summary>
    private void OnLoaded(object? sender, RoutedEventArgs e)
    {
        if (Model is null)
        {
            DataContext = new LicenseViewerViewModel(OpenLocalFileAsync, CopyTextAsync);
            return;
        }

        StartLoadIfNeeded(Model);
    }

    private void StartLoadIfNeeded(LicenseViewerViewModel model)
    {
        if (ReferenceEquals(_loadedModel, model)) return;
        _lifetimeSource.Cancel();
        _lifetimeSource.Dispose();
        _lifetimeSource = new CancellationTokenSource();
        _loadedModel    = model;
        _ = LoadAsync(model, _lifetimeSource.Token);
    }

    private void OnUnloaded(object? sender, RoutedEventArgs e)
    {
        _lifetimeSource.Cancel();
        _loadedModel = null;
        _subscribedModel?.CancelLoad();
        if (_subscribedModel is not null)
        {
            _subscribedModel.PropertyChanged -= OnModelPropertyChanged;
            _subscribedModel = null;
        }
    }

    private async Task LoadAsync(LicenseViewerViewModel model, CancellationToken token)
    {
        await model.LoadAsync(token);
        if (token.IsCancellationRequested || !ReferenceEquals(Model, model)) return;
        UpdateTabStates();
        ApplySelection();
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_subscribedModel is not null)
        {
            _subscribedModel.PropertyChanged -= OnModelPropertyChanged;
            _subscribedModel = null;
        }

        if (Model is not { } model)
        {
            _lifetimeSource.Cancel();
            _loadedModel = null;
            return;
        }

        _subscribedModel = model;
        model.PropertyChanged += OnModelPropertyChanged;
        UpdateTabStates();
        ApplySelection();
        if (IsLoaded) StartLoadIfNeeded(model);
    }

    private void OnModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(LicenseViewerViewModel.SelectionStart) or
                              nameof(LicenseViewerViewModel.SelectionEnd) or
                              nameof(LicenseViewerViewModel.CurrentContent))
        {
            ApplySelection();
        }
        else if (e.PropertyName == nameof(LicenseViewerViewModel.SelectedIndex))
        {
            UpdateTabStates();
        }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.F && e.KeyModifiers == KeyModifiers.Control)
        {
            e.Handled = true;
            SearchBox.Focus();
            SearchBox.SelectAll();
            return;
        }

        base.OnKeyDown(e);
    }

    private void OnTabClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string indexText } && int.TryParse(indexText, out var index) &&
            Model is { } model)
        {
            model.SelectDocument(index);
            UpdateTabStates();
            ApplySelection();
        }
    }

    private void UpdateTabStates()
    {
        var selected = Model?.SelectedIndex ?? 0;
        ThirdPartyNoticesTab.Classes.Set("selected", selected == 0);
        NoticeTab.Classes.Set("selected", selected == 1);
        LicenseTab.Classes.Set("selected", selected == 2);
        TabItemLabel(ThirdPartyNoticesTab, "第三方开源声明", selected == 0);
        TabItemLabel(NoticeTab, "NOTICE", selected == 1);
        TabItemLabel(LicenseTab, "许可证", selected == 2);
    }

    private static void TabItemLabel(Button button, string label, bool selected) =>
        AutomationProperties.SetHelpText(button, selected ? $"{label}（当前）" : label);

    private void OnDocumentBodyPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property != TextBox.TextProperty) return;
        ApplySelection();
    }

    /// <summary>
    ///     <para>
    ///         按当前匹配的起止设置只读正文选区并滚动到可见位置；不改变正文文本，不抢搜索框焦点。
    ///     </para>
    ///     <para>
    ///         Selects the current match range in the read-only body and scrolls it into view without changing the text
    ///         or stealing focus from the search box.
    ///     </para>
    /// </summary>
    private void ApplySelection()
    {
        if (_applyingSelection || Model is not { } model) return;
        _applyingSelection = true;
        try
        {
            var start  = model.SelectionStart;
            var end    = model.SelectionEnd;
            var length = model.CurrentContent.Length;
            if (start is null || end is null || start.Value < 0 || end.Value > length || end.Value <= start.Value)
            {
                DocumentBody.ClearSelection();
                return;
            }

            DocumentBody.SelectionStart = start.Value;
            DocumentBody.SelectionEnd   = end.Value;
            var line = DocumentBody.GetLineCount() > 0
                ? Math.Clamp(CountLinesBefore(model.CurrentContent, start.Value), 0,
                             Math.Max(0, DocumentBody.GetLineCount() - 1))
                : 0;
            DocumentBody.ScrollToLine(line);
        }
        finally
        {
            _applyingSelection = false;
        }
    }

    private static int CountLinesBefore(string text, int offset)
    {
        var lines = 0;
        var limit = Math.Clamp(offset, 0, text.Length);
        for (var index = 0; index < limit; index++)
            if (text[index] == '\n')
                lines++;
        return lines;
    }

    private async Task CopyTextAsync(string text)
    {
        if (TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard)
            throw new InvalidOperationException("无法访问系统剪贴板。");
        await clipboard.SetTextAsync(text);
    }

    /// <summary>
    ///     <para>在文件资源管理器中定位当前文档对应文件；文件缺失时返回空字符串。</para>
    ///     <para>
    ///         Reveals the current document's file in the file manager; returns an empty string when the file is missing.
    ///     </para>
    /// </summary>
    private Task<string> OpenLocalFileAsync(LicenseDocument document) =>
        Task.Run(() => LicenseFileOpener.RevealInFileManager(document));

    private async void OnRetryClick(object? sender, RoutedEventArgs e)
    {
        if (Model is not { } model) return;
        await LoadAsync(model, _lifetimeSource.Token);
    }

    private void OnBackClick(object? sender, RoutedEventArgs e) => BackRequested?.Invoke(this, EventArgs.Empty);

    private void OnCloseClick(object? sender, RoutedEventArgs e) => CloseRequested?.Invoke(this, EventArgs.Empty);
}
