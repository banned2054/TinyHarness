using TinyHarness.Core.Services.Runtime.WindowsSandbox;

namespace TinyHarness.Cli.Commands;

/// <summary>
///     <para>TinyHarness 的帮助文本。CLI 与文档共用同一套命令含义，避免两处各自漂移。</para>
///     <para>
///         Help text for TinyHarness. The CLI and documentation share one set of command meanings
///         so they cannot drift apart.
///     </para>
/// </summary>
internal static class HelpText
{
    /// <summary>
    ///     <para>顶层用法总览。</para>
    ///     <para>The top-level usage overview.</para>
    /// </summary>
    public const string Overview = """
        TinyHarness - a local coding-agent harness (Chat Completions)

        Usage:
          tinyharness                                         (interactive session selection)
          tinyharness run [--config <path>] [--reasoning status|content] [--] "your prompt"
          tinyharness [--reasoning status|content] "your prompt" (verbless)
          tinyharness chat [--config <path>] [--reasoning status|content] (interactive multi-turn session)
          tinyharness smoke [--config <path>]                  (offline tool-flow smoke)
          tinyharness mcp                                      (local MCP stdio worker)
          tinyharness init                                     (create the user config)
          tinyharness config show | config set <key> <value>
          tinyharness provider list | provider add <name> | provider use <name>
          tinyharness auth set <name> [--env <VAR>] [--store]
          tinyharness model list | model add <model-id> --context-window <tokens> | model use <model-id>
          tinyharness doctor [--connect]
          tinyharness sandbox status | sandbox provision [--yes] | sandbox verify [--yes]
          tinyharness session list | session show <session-id>
          tinyharness session store status --directory <abs store dir>
          tinyharness session store prepare|resume|preserve --directory <abs> --backup-dir <abs>
          tinyharness session store migrate --directory <abs> --backup-dir <abs> --yes [--sidebar-preferences <abs file>]
          tinyharness session store abort --directory <abs> --backup-dir <abs> --restore-dir <abs>
          tinyharness session store rollback --directory <abs> --backup-dir <abs>
            [--confirm-rollback --preview-hash <hash> --restore-dir <abs>]
          tinyharness session store backup --directory <abs> --output <abs backup dir>
          tinyharness session store verify --backup <abs backup dir>
          tinyharness session store restore --directory <abs> --backup <abs> --yes
          tinyharness rules list | add | edit | enable | disable | delete | confirm
          tinyharness help [<command>]

        Management commands are never sent to the model. To prompt with text that starts
        with a command name, put it after `run --`, e.g. tinyharness run -- "init notes".
        Everything after `--` is the prompt.

        Run 'tinyharness help <command>' for details about a command.
        """;

    public const string Verbless = """
        Usage:
          tinyharness [--reasoning status|content] "your prompt"

        Sends the prompt to the configured model through the agent loop. --config and
        --reasoning are recognized while parsing the prompt; use `run --` when it starts with a
        command name or contains '--'.
        --reasoning defaults to status (cycling dots); content streams readable reasoning.
        """;

    public const string Run = """
        Usage:
          tinyharness run [--config <path>] [--reasoning status|content] [--] "your prompt"

        Runs one agent task. --config and --reasoning are recognized before `--`. Everything after
        `--` is the prompt, so `run -- "config your editor"` sends the whole text as a prompt.

        Request status shows elapsed seconds with cycling dots, changing from waiting to reasoning.
        Per-request diagnostics and usage stay in the session log. Redirected output gets
        one notice per status change. --reasoning content streams readable
        reasoning separately from the answer, with known secrets redacted. Opaque data and
        internal compaction text are never displayed. This option does not change model settings.

        Without --config the lookup order is:
          1. the user config (tinyharness init creates it)
          2. built-in defaults

        A tinyharness.json in the working directory is never read automatically; only
        an explicit --config file participates, so opening a directory cannot silently
        override the application configuration.

        A workspace without saved trust is read-only in noninteractive runs. Interactive
        startup asks whether to trust it; trust permits normal approval prompts, not automatic
        command execution. Directory authorization may require Windows UAC.
        """;

    public const string Chat = """
        Usage:
          tinyharness chat [--config <path>] [--session <id>] [--reasoning status|content]

        Starts an interactive entry against the configured model and workspace. Invoking
        tinyharness without arguments opens the same entry. Startup lists stored sessions;
        no session is created until /new or the first ordinary request. Use /sessions to
        list all stored sessions (* marks the current one), /new to create and select an
        empty saved session, and /switch <session-id> to resume one using its full 32-hex ID.
        Listing, creating and switching do not call the model. During a run, /new and
        /switch request cancellation and wait for cleanup and persistence before switching.
        A failed switch keeps the current session. Unsaved changes prevent leaving it.
        Request status shows elapsed seconds with cycling dots, changing from waiting to reasoning.
        Per-request diagnostics and usage stay in the session log; redirected output gets
        one notice per status change. --reasoning content streams readable
        reasoning separately from the answer, redacting known secrets. Internal compaction
        text and opaque data are never displayed. The choice also applies when resuming.
        At the input prompt, each line starts a user turn. During an active run, ordinary
        text is saved as an amendment and applied at a safe boundary; obsolete unstarted
        plans require replanning and fresh approval. Approval replies stay separate.
        /pause waits at a model/tool boundary, /resume continues, /cancel requests cleanup,
        and /work inspects work-item claims and the number of unapplied amendments.
        Tool approvals are scoped to the current run only.

        Ctrl+C cancels the active turn (the session keeps running; start a new turn
        afterwards). Ctrl+C at the prompt or EOF (Ctrl+Z then Enter on Windows) ends the
        session. Every finished turn is appended to the single JSONL log in the protected
        session store, where 'tinyharness session list' / 'session show <id>' can inspect
        it strictly offline. A failed save is reported as "not reliably saved" and never
        presented as success. Protocol messages, tool arguments and reasoning are stored
        verbatim, without redaction or encryption by the harness; pasted secrets can be saved.
        Inspection output and audit remain redacted. Keep the session store private.

        --session <id> resumes a stored session directly at startup. It and /switch require the
        same workspace, endpoint, model and chat api as the stored session, and the stored
        opaque reasoning payloads must pass their integrity check; any mismatch refuses the
        resume instead of replaying changed content. Incomplete trailing tool groups are
        rewound; unknown side effects block further writes/process execution until inspected
        and acknowledged. Only tinyharness.session-log/1 is supported.

        chat takes no prompt argument; use `run -- "text"` for a one-shot prompt.

        Trusted cumulative limits live in user-config settings.runBudget: maxModelRequests
        (including summaries), maxToolExecutions, maxWallClockSeconds and maxTotalTokens.
        All four default to 0 (tracking only); positive values enable their limits. Tool
        timeouts and user cancellation remain active.
        Project configuration cannot override them. Missing usage is estimated; budget
        tokens are not exact charges. BudgetLimitReached preserves its reason and counters.
        Work-item completion is a claim, not test evidence. Saved unapplied amendments
        remain inspectable after cancellation/restart and are not automatically replayed.

        /trust is a host command at the input prompt. It changes workspace trust without
        sending a model request, and on Windows with workspace-write sandbox enabled it can also
        explicitly repair workspace ACLs when needed. Read-only workspaces permit
        list/search/read only; patch and shell are disabled. Trust is saved per exact directory
        identity outside sandbox write roots. Windows directory authorization is separate from
        sandbox provisioning.
        """;

    public const string Smoke = """
        Usage:
          tinyharness smoke [--config <path>]

        Runs the offline tool-flow smoke: a scripted model drives list/search/read/patch and
        process tools through the permission flow in a temporary workspace. No network, no
        API key. --config only supplies the model name and budget fields.
        """;

    public const string Mcp = """
        Usage:
          tinyharness mcp

        Starts the local MCP stdio server for editor/agent clients such as Codex. Protocol
        messages are newline-delimited JSON on stdin/stdout (UTF-8); all diagnostics go to
        stderr. It serves only the `ask_glm` tool through a fresh, read-only worker run. Permitted
        file contents are sent to the configured model endpoint; the worker cannot write files or
        run commands. Cancellation notifications, client disconnect and Ctrl+C cancel active work.

        The worker reads only the TinyHarness user config (shown by `tinyharness config show`),
        using its default provider profile and explicitly selected model. It never reads a target
        workspace's `tinyharness.json` or its `commandRules`. By default the workspace is the
        process working directory; trusted overrides and worker budgets live under
        `settings.worker` in the user config. Configure a provider, model and credential first.

        Register it in the MCP client with command `tinyharness` and argument `mcp`. Closing
        stdin shuts the server down; Ctrl+C exits without writing diagnostics to stdout.
        """;

    public const string Init = """
        Usage:
          tinyharness init

        Interactive guide that creates the user config: provider profile (endpoint), API key
        source, default model, and its context window. The user config is stored at:

          Windows : %APPDATA%\tinyharness\user-config.json
          Other   : $XDG_CONFIG_HOME/tinyharness/user-config.json (~/.config when unset)

        Override the directory with the TINYHARNESS_USER_CONFIG_DIR environment variable.
        Plain JSON stores references only; the API key never lands in the file.
        """;

    public const string Config = """
        Usage:
          tinyharness config show
          tinyharness config set <key> <value>

        config show prints the effective values, where each one comes from, and the absolute
        config file paths. API key material is never printed; only its availability.

        config set writes non-sensitive defaults to the user config. Supported keys:
          maxAgentSteps, reservedOutputTokens, compactionThreshold,
          defaultToolTimeoutSeconds, sessionDirectory, sessionStoreDirectory

        maxAgentSteps defaults to 0 (unlimited); a positive value enables a per-run step limit.

        Endpoint, profile, model, and API key changes use the provider, model, and auth
        commands instead. Use --config to run tasks against a project config file.
        """;

    public const string Provider = """
        Usage:
          tinyharness provider list
          tinyharness provider add <name>
          tinyharness provider edit <name>
          tinyharness provider use <name>

        Named provider profiles live in the user config. Each profile holds an endpoint, an
        API key reference, and its model list. `provider add` guides through the fields
        interactively; add rejects duplicate names and does not select a default.
        `provider edit` preserves all models; `provider use` selects the default profile.
        """;

    public const string Auth = """
        Usage:
          tinyharness auth set <name> [--env <VAR>] [--store]

        Sets how the API key for a profile is found:
          --env <VAR>          read the key from environment variable <VAR> at run time
          --store              save the key in the Windows Credential Manager under
                               'TinyHarness:<name>' (hidden input); JSON stores the
                               reference only
        With no flag the command asks interactively. Authentication does not write the key
        value to the user config, logs, sessions, or command output. Secrets pasted into chat
        messages can still be stored verbatim as conversation content.
        """;

    public const string Model = """
        Usage:
          tinyharness model list [--provider <name>]
          tinyharness model add <model-id> --context-window <tokens> [--provider <name>]
            [--display-name <name>] [--efforts <comma-separated-ids>] [--default-effort <id|default>]
          tinyharness model use <model-id> [--provider <name>]
          tinyharness model edit <model-id> [--provider <name>]

        Manages the model list of a profile. The context window is always explicit; it is
        never inferred from the model name. `model list` shows the locally configured
        models; remote model discovery is not performed. `model edit` opens a form for
        display name, window, declared efforts and default effort; the API ID stays fixed.
        """;

    public const string Doctor = """
        Usage:
          tinyharness doctor [--connect]

        Checks configuration, paths, and credential availability without network access:
        endpoint URL, model, context budgets, workspace, session directory, and API key.

        --connect additionally sends one minimal model request to the configured endpoint.
        This uses the network and may incur charges; it never runs tools.
        """;

    /// <summary>
    ///     <para>
    ///         sandbox 帮助文本；探测端点引用验收限额常量，保证描述与实际目标不漂移。
    ///     </para>
    ///     <para>
    ///         The sandbox help text; the probe endpoint references the acceptance
    ///         limits constant so the description cannot drift from the actual target.
    ///     </para>
    /// </summary>
    public static string Sandbox => $"""
        Usage:
          tinyharness sandbox status
          tinyharness sandbox provision [--yes]
          tinyharness sandbox verify [--yes] [--network <restricted|enabled>] [--case <name>[,<name>...]] [--workspace <path>]

        Management entry for the Windows tool-process sandbox (trusted user settings,
        settings.windowsSandbox in the user config). None of the subcommands sends
        input to a model.

        sandbox status is strictly read-only: it prints the trusted settings, the
        protocol versions this build expects, and the readiness inspection
        (component files, setup marker, capability SIDs, account credentials). Exit 0
        when not configured or ready; exit 1 when any problem is reported.

        sandbox provision runs the elevated setup helper once (UAC). It creates or
        resets machine-level state: local group TinyHarnessUsers, the local
        accounts TinyHarnessOffline/TinyHarnessOnline (fresh random passwords
        that never expire), registry entries hiding those accounts, firewall
        rules plus WFP block filters for the offline account, and directory ACLs
        for the sandbox home and the declared write roots. These names belong to
        the TinyHarness independent-namespace fork of the sandbox components
        (the setup/runner binary file names, payload fields, DPAPI, and the IPC
        protocol are unchanged; no service is installed). sandboxHome may stay
        blank in the trusted settings and defaults to a fixed per-user home
        (%LOCALAPPDATA%\tinyharness\windows-sandbox-home), independent of the
        Codex release's home; markers or credentials still naming the legacy
        Codex accounts are refused and must be re-provisioned. Re-provisioning
        resets this namespace's account passwords and can disturb other homes
        sharing this fork's namespace on the same machine; there is no uninstall
        or rollback. The command asks for confirmation first; --yes skips it
        (non-interactive use requires --yes). Every elevation attempt is
        appended to <sandboxHome>\.sandbox\tinyharness-provision.jsonl. Exit 0
        only when the helper succeeded and the re-inspection is ready.

        sandbox verify is the opt-in isolation acceptance: a REAL system test that
        runs a fixed matrix of sandboxed commands (one ACL refresh + runner per
        command) in a disposable workspace under %TEMP%\TinyHarness by default,
        covering identity, deny-read/deny-write probes, network blocking, exit-code
        and timeout semantics, cancellation, runner protocol failure, large output,
        and host-abandonment reclamation. It requires the sandbox to be configured,
        enabled, and provisioned; it never provisions or configures Firewall/WFP.
        Ordinary refresh prepares acceptance-directory ACLs. It never falls back
        to host execution. Run it only in an
        environment authorized for such testing. It prints a per-case table and
        writes a JSON report to <sandboxHome>\.sandbox\tinyharness-verify-*.json.
        --case selects a subset of cases by stable name; --workspace overrides the
        acceptance workspace. The command asks for confirmation first; --yes skips
        it (non-interactive use requires --yes). Exit 0 only when every selected
        gated case passed with no INDETERMINATE result; exit 4 otherwise.
        Network cases: network-denied (IPv4/IPv6 TCP loopback gated by mode,
        non-loopback IPv4 denied), network-udp (IPv4/IPv6 loopback and non-loopback
        IPv4 denied), network-dns (TCP/UDP 53/853 on IPv4/IPv6 loopback denied).
        Each target requires host nonce-ACK controls before and after the sandbox
        probe. Listeners bind explicit local addresses only, using ephemeral ports
        or exclusive 53/853; unavailable targets remain INDETERMINATE. Windows may
        show a firewall prompt and user choices may persist rules. Do not open
        public-network access for the test. DNS coverage is direct port reachability,
        not system-resolver/service-proxy behavior or complete leak prevention.

        --network selects the acceptance network mode; the default restricted keeps
        the fixed 17-case matrix unchanged. enabled runs a compact online case set
        (identity, proxy environment, external request through the configured proxy,
        host-loopback reachability of the proxy endpoint, and the security
        invariants metadata-protected, write-denied-outside-roots,
        credentials-dir-unreadable, deny-probe). Every command runs under the
        online account and the external request only targets the acceptance
        limits' lightweight read-only endpoint ({WindowsSandboxAcceptanceLimits.Default.OnlineExternalProbeUrl}) through
        the configured proxy; --case filters case names and never widens that
        target. The standing online policy and TCP loopback are mutually
        exclusive, so an enabled run requires settings.windowsSandbox.allowTcpLoopback
        to be false. Under restricted, env-proxy-echo and network-external stay
        available as opt-in negative controls asserting the proxy keys are absent
        and an external request fails.
        (An internal verify-worker subcommand exists for the host-abandonment case;
        it is not part of the public interface.)
        """;

    public const string Session = """
        Usage:
          tinyharness session list
          tinyharness session show <session-id>
          tinyharness session initialize-projects [after-session-id]

        Strictly offline inspection of tinyharness.session-log/1 sessions: no API key
        is read, no model is called, no tool runs, and no workspace file is opened for writing.

        session list prints sessions in the protected session store (default
        %LOCALAPPDATA%\tinyharness\sessions, overridden by settings.sessionStoreDirectory
        in the user config or the TINYHARNESS_SESSION_STORE_DIR environment variable).
        Damaged entries are reported without stopping the list.

        session show prints session history and the turn/run inspection summary.
        Damaged or unknown log formats are rejected. Raw protocol messages and opaque
        reasoning are not printed.

        list/show are read-only and display saved project ownership (or missing project information).
        initialize-projects explicitly appends ownership to at most 100 legacy logs per call,
        without credentials, models or tools. IMPORTANT: older programs cannot read logs
        after project-binding is written. Use the printed cursor for the next batch;
        after the final batch, run again without a cursor to retry pending/failed entries.
        """;

    /// <summary>
    ///     <para>session store 子命令帮助：迁移、备份、校验与恢复都只操作 store 目录内的文件，不联网。</para>
    ///     <para>The session store help: migration, backup, verification, and restore only touch files in the store directory and never use the network.</para>
    /// </summary>
    public const string SessionStore = """
        Usage:
          tinyharness session store status --directory <abs store dir>
          tinyharness session store prepare|resume|preserve --directory <abs> --backup-dir <abs>
          tinyharness session store migrate --directory <abs> --backup-dir <abs> --yes [--sidebar-preferences <abs file>]
          tinyharness session store abort --directory <abs> --backup-dir <abs> --restore-dir <abs>
          tinyharness session store rollback --directory <abs> --backup-dir <abs>
            [--confirm-rollback --preview-hash <hash> --restore-dir <abs>]
          tinyharness session store backup --directory <abs store dir> --output <abs backup dir>
          tinyharness session store verify --backup <abs backup dir>
          tinyharness session store restore --directory <abs store dir> --backup <abs backup dir> --yes

        Offline management of one session store's business database (session-store.db).
        No API key is read, no model is called, no tool runs, and legacy JSON/JSONL files are
        never deleted.

        Use --json for maintenance results. Exit 0 success, 2 blocked, 8 read-only, 9 rejected.
        Prepare into a new backup directory before migrating. Reuse that directory to resume,
        abort or preview rollback. Abort and confirmed rollback publish only to a separate
        empty directory. Rollback preserves SQLite even when no new writes are reported.

        backup writes session-store.db into the output directory through SQLite's online
        backup API and refuses to overwrite an existing backup. verify checks structure,
        integrity, identity, and schema version read-only. restore requires a completed
        migration whose recorded identity matches the backup, preserves the current database
        as session-store.db.pre-restore-<unixms>, commits the backup through a temporary file,
        re-checks integrity and foreign keys, and deletes only the rebuildable
        session-index.db/-wal/-shm files so the archive projection can be re-derived. A stale
        session-store.db-wal/-shm must be moved aside before the replacement; failing to move it
        aborts the restore instead of reporting success, because the leftover journal would be
        applied to the newly restored file.
        """;

    public const string Rules = """
        Usage:
          tinyharness rules list
          tinyharness rules add <id> --executable <path-or-name> [--workspace <abs>] [--cwd <rel>] [--match exact|prefix] [--yes] [-- <args...>]
          tinyharness rules edit <id> [--workspace <abs>] [--executable <path-or-name>] [--cwd <rel>] [--match exact|prefix] [--enabled true|false] [--yes] [-- <args...>]
          tinyharness rules enable <id> [--workspace <path>] [--yes]
          tinyharness rules disable <id> [--workspace <path>]
          tinyharness rules delete <id> [--workspace <path>]
          tinyharness rules confirm <id> [--workspace <path>] [--yes]
          tinyharness rules reset-invalid [--yes]
          tinyharness rules reset-revocation-ledger [--yes]

        Manages persistent host command rules stored under <user-config-dir>/rules/default.rules.json.
        IDs are unique within a workspace. Select it with --workspace or run from its root.
        Rules apply only to shell mode=direct with executionScope=host inside the bound workspace.
        Create, enable, confirm, and scope-widening edits require explicit confirmation and bind the
        rule revision plus verified executable file identity in trusted user settings.
        reset-revocation-ledger clears rule confirmations in the selected configuration, then
        atomically replaces the corrupt ledger with a new confirmation generation under the rule
        lock. Every configuration sharing the ledger must confirm its rules again. Rule definitions
        are preserved. If clearing confirmations fails, the corrupt ledger keeps matching disabled.
        """;

    /// <summary>
    ///     <para>判断是否为已知 help 主题。</para>
    ///     <para>Whether a name is a known help topic.</para>
    /// </summary>
    public static bool IsKnownCommand(string name)
    {
        return name.ToLowerInvariant() switch
        {
            "run"      => true,
            "chat"     => true,
            "smoke"    => true,
            "mcp"      => true,
            "init"     => true,
            "config"   => true,
            "provider" => true,
            "auth"     => true,
            "model"    => true,
            "doctor"   => true,
            "sandbox"  => true,
            "session"  => true,
            "session-store" => true,
            "rules"    => true,
            "help"     => true,
            _          => false
        };
    }

    /// <summary>
    ///     <para>返回某个主题的帮助文本；未知主题返回总览。</para>
    ///     <para>Returns the help text for a topic; the overview for unknown topics.</para>
    /// </summary>
    public static string For(string? topic)
    {
        return topic?.ToLowerInvariant() switch
        {
            "run"      => Run,
            "chat"     => Chat,
            "smoke"    => Smoke,
            "mcp"      => Mcp,
            "init"     => Init,
            "config"   => Config,
            "provider" => Provider,
            "auth"     => Auth,
            "model"    => Model,
            "doctor"   => Doctor,
            "sandbox"  => Sandbox,
            "session"  => Session,
            "session-store" => SessionStore,
            "rules"    => Rules,
            _          => Overview
        };
    }
}
