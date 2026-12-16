using System.Collections.ObjectModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using TinyHarness.Core.Models.Permissions;
using TinyHarness.Core.Services.Permissions;

namespace TinyHarness.Desktop.ViewModels;

/// <summary>
///     <para>设置页中单条持久宿主命令规则的展示项与行内操作命令。</para>
///     <para>One display row and inline action commands for a persistent host command rule in settings.</para>
/// </summary>
public sealed class CommandRuleItemViewModel
{
    public CommandRuleItemViewModel(
        PersistentCommandRuleEntry entry,
        CommandRulesSettingsViewModel owner)
    {
        Entry = entry;
        Rule  = entry.Rule;
        EditCommand    = new RelayCommand(() => owner.LoadIntoEditor(entry.Rule));
        ConfirmCommand = new AsyncCommand(() => owner.PreviewActionAsync(PersistentCommandRuleAction.Confirm, entry.Rule),
                                          owner.ShowError);
        EnableCommand  = new AsyncCommand(() => owner.PreviewActionAsync(PersistentCommandRuleAction.Enable, entry.Rule),
                                          owner.ShowError);
        DisableCommand = new AsyncCommand(() => owner.CommitImmediateAsync(PersistentCommandRuleAction.Disable, entry.Rule),
                                          owner.ShowError);
        DeleteCommand  = new AsyncCommand(() => owner.CommitImmediateAsync(PersistentCommandRuleAction.Delete, entry.Rule),
                                          owner.ShowError);
    }

    public PersistentCommandRuleEntry Entry { get; }
    public PersistentCommandRule      Rule  { get; }

    public string Id => Rule.Id;
    public string StatusLabel => Entry.Status switch
    {
        PersistentCommandRuleStatus.Active                    => "已生效",
        PersistentCommandRuleStatus.Disabled                  => "已停用",
        PersistentCommandRuleStatus.PendingConfirmation       => "待确认",
        PersistentCommandRuleStatus.ExecutableIdentityChanged => "程序已变更（待重新确认）",
        PersistentCommandRuleStatus.WorkspaceChanged          => "工作区已变更（待重新确认）",
        _                                                     => "无效"
    };

    public string MatchLabel => Rule.Match == PersistentCommandRuleMatchKind.Prefix ? "前缀 (prefix，允许追加参数)" : "精确 (exact)";
    public string CommandSummary => $"{Rule.Executable} {PersistentCommandRuleStore.FormatArgumentsJson(Rule.Arguments)}".Trim();
    public string ScopeSummary => $"工作区：{Rule.WorkspaceRoot}（cwd: {Rule.WorkingDirectory}）";
    public string Diagnostic => Entry.Diagnostic ?? string.Empty;
    public bool   HasDiagnostic => !string.IsNullOrWhiteSpace(Entry.Diagnostic);

    public bool CanConfirm => Entry.Status is PersistentCommandRuleStatus.PendingConfirmation
                                           or PersistentCommandRuleStatus.ExecutableIdentityChanged
                                           or PersistentCommandRuleStatus.WorkspaceChanged;
    public bool CanEnable  => !Rule.Enabled;
    public bool CanDisable => Rule.Enabled;

    public RelayCommand EditCommand    { get; }
    public AsyncCommand ConfirmCommand { get; }
    public AsyncCommand EnableCommand  { get; }
    public AsyncCommand DisableCommand { get; }
    public AsyncCommand DeleteCommand  { get; }
}

/// <summary>
///     <para>
///         桌面设置页的持久宿主命令规则管理视图模型：展示规则与生效状态，支持新增、编辑、启用、停用、
///         删除、确认手动编辑的 JSON 差异，以及从损坏文件恢复。
///     </para>
///     <para>
///         Desktop settings view model for managing persistent host command rules: displays rules and status,
///         supports add/edit/enable/disable/delete, confirms manually edited JSON diffs, and recovers invalid files.
///     </para>
/// </summary>
public sealed class CommandRulesSettingsViewModel : ObservableObject
{
    private readonly Func<Task>                   _onConfigChanged;
    private readonly PersistentCommandRuleService _service;

    private bool                           _canResetInvalidFile;
    private string                         _editorArgumentsText    = string.Empty;
    private string                         _editorExecutable       = string.Empty;
    private string                         _editorRuleId           = string.Empty;
    private bool                           _editorUsePrefixMatch;
    private string                         _editorWorkingDirectory = ".";
    private string                         _editorWorkspaceRoot    = string.Empty;
    private string                         _fileError              = string.Empty;
    private string                         _fileRevision           = string.Empty;
    private PersistentCommandRuleProposal?      _pendingProposal;
    private PersistentCommandRuleResetProposal? _pendingResetProposal;
    private string                              _statusNotice           = string.Empty;

    public CommandRulesSettingsViewModel(string userConfigPath, Func<Task>? onConfigChanged = null)
    {
        _service         = new PersistentCommandRuleService(userConfigPath);
        _onConfigChanged = onConfigChanged ?? (() => Task.CompletedTask);

        ReloadCommand = new AsyncCommand(LoadAsync, ShowError);
        PreviewSaveCommand = new AsyncCommand(PreviewSaveFromEditorAsync, ShowError);
        ConfirmProposalCommand = new AsyncCommand(ConfirmPendingProposalAsync, ShowError);
        CancelProposalCommand = new RelayCommand(ClearPendingProposal);
        ResetInvalidCommand = new AsyncCommand(PreviewResetInvalidFileAsync, ShowError);
    }

    public ObservableCollection<CommandRuleItemViewModel> Rules { get; } = [];

    public string RulesFilePath => _service.RulesFilePath;

    public string FileError
    {
        get => _fileError;
        private set
        {
            if (SetProperty(ref _fileError, value)) OnPropertyChanged(nameof(HasFileError));
        }
    }

    public bool HasFileError => !string.IsNullOrWhiteSpace(_fileError);

    public bool CanResetInvalidFile
    {
        get => _canResetInvalidFile;
        private set => SetProperty(ref _canResetInvalidFile, value);
    }

    public string StatusNotice
    {
        get => _statusNotice;
        private set
        {
            if (SetProperty(ref _statusNotice, value)) OnPropertyChanged(nameof(HasStatusNotice));
        }
    }

    public bool HasStatusNotice => !string.IsNullOrWhiteSpace(_statusNotice);

    public string EditorRuleId
    {
        get => _editorRuleId;
        set => SetProperty(ref _editorRuleId, value);
    }

    public string EditorWorkspaceRoot
    {
        get => _editorWorkspaceRoot;
        set => SetProperty(ref _editorWorkspaceRoot, value);
    }

    public string EditorWorkingDirectory
    {
        get => _editorWorkingDirectory;
        set => SetProperty(ref _editorWorkingDirectory, value);
    }

    public string EditorExecutable
    {
        get => _editorExecutable;
        set => SetProperty(ref _editorExecutable, value);
    }

    public bool EditorUsePrefixMatch
    {
        get => _editorUsePrefixMatch;
        set => SetProperty(ref _editorUsePrefixMatch, value);
    }

    public string EditorArgumentsText
    {
        get => _editorArgumentsText;
        set => SetProperty(ref _editorArgumentsText, value);
    }

    public PersistentCommandRuleProposal? PendingProposal
    {
        get => _pendingProposal;
        private set
        {
            if (!SetProperty(ref _pendingProposal, value)) return;
            OnPropertyChanged(nameof(HasPendingProposal));
            OnPropertyChanged(nameof(PendingProposalText));
        }
    }

    public PersistentCommandRuleResetProposal? PendingResetProposal
    {
        get => _pendingResetProposal;
        private set
        {
            if (!SetProperty(ref _pendingResetProposal, value)) return;
            OnPropertyChanged(nameof(HasPendingProposal));
            OnPropertyChanged(nameof(PendingProposalText));
        }
    }

    public bool HasPendingProposal => _pendingProposal is not null || _pendingResetProposal is not null;

    public string PendingProposalText => _pendingProposal is { } proposal
        ? string.Join(Environment.NewLine, proposal.DiffLines.Concat(proposal.RiskFacts))
        : _pendingResetProposal is { } reset
            ? string.Join(Environment.NewLine,
                          [
                              $"操作：重置损坏的规则文件 '{reset.FilePath}' 并撤销全部规则确认",
                              $"观察到的错误：{reset.ObservedFileError}",
                              $"文件快照哈希：{reset.ObservedContentHash}",
                              "提交前会在锁内复核文件仍处于该损坏快照；若文件已被修复则自动中止重置。"
                          ])
            : string.Empty;

    public AsyncCommand ReloadCommand          { get; }
    public AsyncCommand PreviewSaveCommand     { get; }
    public AsyncCommand ConfirmProposalCommand { get; }
    public RelayCommand CancelProposalCommand  { get; }
    public AsyncCommand ResetInvalidCommand    { get; }

    public async Task LoadAsync()
    {
        var loaded = await _service.LoadAsync(CancellationToken.None);
        _fileRevision       = loaded.FileRevision;
        CanResetInvalidFile = loaded.FailureKind == PersistentCommandRuleLoadFailureKind.InvalidRulesFile;
        if (!CanResetInvalidFile) PendingResetProposal = null;

        FileError = loaded.FileError is not { } error ? string.Empty : loaded.FailureKind switch
        {
            PersistentCommandRuleLoadFailureKind.InvalidRulesFile =>
                $"规则文件内容无效，所有持久命令规则均未生效。{Environment.NewLine}{error}",
            PersistentCommandRuleLoadFailureKind.RevocationLedgerUnreadable =>
                $"撤销账本无法读取或内容无效，所有持久命令规则均未生效。{Environment.NewLine}{error}{Environment.NewLine}" +
                "请在终端运行 tinyharness rules reset-revocation-ledger。修复后请重新加载并重新确认规则。",
            _ => $"无法加载持久命令规则，所有持久命令规则均未生效。{Environment.NewLine}{error}"
        };

        Rules.Clear();
        foreach (var entry in loaded.Entries) Rules.Add(new CommandRuleItemViewModel(entry, this));
    }

    internal void LoadIntoEditor(PersistentCommandRule rule)
    {
        EditorRuleId           = rule.Id;
        EditorWorkspaceRoot    = rule.WorkspaceRoot;
        EditorWorkingDirectory = rule.WorkingDirectory;
        EditorExecutable       = rule.Executable;
        EditorUsePrefixMatch   = rule.Match == PersistentCommandRuleMatchKind.Prefix;
        EditorArgumentsText    = PersistentCommandRuleStore.FormatArgumentsJson(rule.Arguments);
        StatusNotice           = $"已载入规则 '{rule.Id}' 到编辑区。";
    }

    internal async Task PreviewActionAsync(PersistentCommandRuleAction action, PersistentCommandRule rule)
    {
        StatusNotice = string.Empty;
        var proposal = await _service.PrepareInWorkspaceAsync(rule.WorkspaceRoot, action, rule.Id, null, _fileRevision, "desktop-rules",
                                                           CancellationToken.None);
        PendingResetProposal = null;
        PendingProposal      = proposal;
    }

    internal async Task CommitImmediateAsync(PersistentCommandRuleAction action, PersistentCommandRule rule)
    {
        StatusNotice = string.Empty;
        var proposal = await _service.PrepareInWorkspaceAsync(rule.WorkspaceRoot, action, rule.Id, null, _fileRevision, "desktop-rules",
                                                           CancellationToken.None);
        var commit = await _service.CommitProposalAsync(proposal, CancellationToken.None);
        PendingProposal = null;
        await LoadAsync();
        await _onConfigChanged();
        StatusNotice = FormatCommitNotice($"已提交规则 '{commit.RuleId}'（{commit.Action}）。", commit.AuditWarning);
    }

    internal void ShowError(Exception exception) => StatusNotice = exception.Message;

    private async Task PreviewSaveFromEditorAsync()
    {
        StatusNotice = string.Empty;
        var id = EditorRuleId.Trim();
        if (string.IsNullOrWhiteSpace(id)) throw new InvalidDataException("请填写规则 ID。");

        var workspace          = EditorWorkspaceRoot.Trim();
        var cwd                = string.IsNullOrWhiteSpace(EditorWorkingDirectory) ? "." : EditorWorkingDirectory.Trim();
        var rawExec            = EditorExecutable.Trim();
        var resolvedWorkingDir = Path.GetFullPath(Path.Combine(workspace, cwd));
        if (!PersistentCommandExecutableResolver.TryResolve(rawExec, resolvedWorkingDir, out var resolvedExec, out var error) ||
            resolvedExec is null)
            throw new InvalidDataException(error ?? "无法解析可执行文件路径。");

        var arguments = ParseEditorArguments(EditorArgumentsText);

        var existingItem = Rules.FirstOrDefault(r => r.Id == id && r.Rule.InWorkspace(workspace));
        var action       = existingItem is not null ? PersistentCommandRuleAction.Update : PersistentCommandRuleAction.Create;
        var candidate = new PersistentCommandRule
        {
            Id               = id,
            Enabled          = existingItem?.Rule.Enabled ?? true,
            Decision         = PersistentCommandRule.AllowDecision,
            ExecutionScope   = PersistentCommandRule.HostScope,
            WorkspaceRoot    = workspace,
            WorkingDirectory = cwd,
            Executable       = resolvedExec.Path,
            Match            = EditorUsePrefixMatch
                ? PersistentCommandRuleMatchKind.Prefix
                : PersistentCommandRuleMatchKind.Exact,
            Arguments = arguments
        };

        var proposal = await _service.PrepareProposalAsync(action, id, candidate, _fileRevision, "desktop-rules",
                                                           CancellationToken.None);
        PendingResetProposal = null;
        PendingProposal      = proposal;
    }

    private async Task ConfirmPendingProposalAsync()
    {
        if (PendingResetProposal is { } resetProposal)
        {
            var resetResult = await _service.ResetInvalidFileAsync(resetProposal, CancellationToken.None);
            PendingResetProposal = null;
            await LoadAsync();
            await _onConfigChanged();
            StatusNotice = FormatCommitNotice("已重置损坏的规则文件并撤销所有旧规则确认。", resetResult.AuditWarning);
            return;
        }

        if (PendingProposal is not { } proposal) return;
        var commit = await _service.CommitProposalAsync(proposal, CancellationToken.None);
        PendingProposal = null;
        await LoadAsync();
        await _onConfigChanged();
        StatusNotice = FormatCommitNotice(
            $"已确认并保存规则 '{commit.RuleId}'（状态：{commit.Status?.ToString() ?? "Deleted"}）。",
            commit.AuditWarning);
    }

    internal static IReadOnlyList<string> ParseEditorArguments(string? rawText)
    {
        if (string.IsNullOrEmpty(rawText)) return [];
        var trimmed = rawText.Trim();
        if (trimmed.Length == 0) return [];

        if (trimmed.StartsWith('['))
        {
            JsonNode? parsed;
            try
            {
                parsed = JsonNode.Parse(trimmed);
            }
            catch (JsonException ex)
            {
                throw new InvalidDataException($"参数 JSON 数组格式无效：{ex.Message}", ex);
            }

            if (parsed is not JsonArray array)
                throw new InvalidDataException("参数必须为字符串数组，例如 [\"build\", \"\"]。");

            var list = new string[array.Count];
            for (var i = 0; i < array.Count; i++)
            {
                if (array[i] is not JsonValue value || !value.TryGetValue<string>(out var item))
                    throw new InvalidDataException($"参数数组第 {i} 项必须是字符串。");
                list[i] = item;
            }

            return list;
        }

        return rawText.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
    }

    private static string FormatCommitNotice(string primary, string? auditWarning) =>
        string.IsNullOrWhiteSpace(auditWarning) ? primary : $"{primary} 审计告警：{auditWarning}";

    private void ClearPendingProposal()
    {
        PendingProposal      = null;
        PendingResetProposal = null;
        StatusNotice         = "已取消待确认的规则变更。";
    }

    private async Task PreviewResetInvalidFileAsync()
    {
        if (!CanResetInvalidFile) return;

        StatusNotice         = string.Empty;
        PendingProposal      = null;
        PendingResetProposal = null;
        var proposal = await _service.PrepareResetInvalidProposalAsync("desktop-rules", CancellationToken.None);
        if (CanResetInvalidFile) PendingResetProposal = proposal;
    }
}
