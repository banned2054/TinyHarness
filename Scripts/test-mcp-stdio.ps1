#requires -Version 7.3
<#
.SYNOPSIS
用普通 Windows 用户运行离线 MCP stdio 握手和两种模型协议的审批测试。
.DESCRIPTION
仅用于 VSTest 查询父进程被拒绝的宿主。先构建 TinyHarness.Tests，再指定可信的输出目录。
只在一次性副本中关闭父进程查询。不会提权或更改管道权限，受限环境下的连接失败仍会报错。
.EXAMPLE
pwsh -File Scripts/test-mcp-stdio.ps1 -TestDirectory TinyHarness.Tests/bin/Release/net11.0
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$TestDirectory,
    [ValidateRange(1, 600)][int]$TimeoutSeconds = 120
)

$ErrorActionPreference = 'Stop'
if (!$IsWindows) { throw 'MCP stdio process tests require Windows.' }
$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
try {
    if ([Security.Principal.WindowsPrincipal]::new($identity).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
        throw 'Run this test in a non-elevated shell.'
    }
} finally {
    $identity.Dispose()
}

function Assert-PlainDirectory([string]$Path) {
    if ([IO.File]::GetAttributes($Path) -band [IO.FileAttributes]::ReparsePoint) {
        throw "Refusing to traverse a reparse point at $Path"
    }
}

function Get-PersistentPath {
    foreach ($scope in 'User', 'Machine') { [string][Environment]::GetEnvironmentVariable('Path', $scope) }
}

# 只管理本次运行的匿名 Job。根进程退出或 Kill(true) 返回都不能证明 testhost 已退出。
if (!('TinyHarness.McpTestJob' -as [type])) {
    Add-Type -Namespace TinyHarness -Name McpTestJob -UsingNamespace Microsoft.Win32.SafeHandles -MemberDefinition @'
    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern SafeFileHandle CreateJobObjectW(IntPtr attributes, IntPtr name);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(SafeFileHandle job, uint kind, ref ExtendedLimits limits, int size);
    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool AssignProcessToJobObject(SafeFileHandle job, SafeProcessHandle process);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool TerminateJobObject(SafeFileHandle job, uint exitCode);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool QueryInformationJobObject(SafeFileHandle job, uint kind, out Accounting info,
                                                        int size, IntPtr returned);

    [StructLayout(LayoutKind.Sequential)]
    private struct Accounting
    {
        public long UserTime, KernelTime, PeriodUserTime, PeriodKernelTime;
        public uint PageFaults, TotalProcesses, ActiveProcesses, TerminatedProcesses;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicLimits
    {
        public long ProcessTime, JobTime;
        public uint LimitFlags;
        public UIntPtr MinWorkingSet, MaxWorkingSet;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass, SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ExtendedLimits
    {
        public BasicLimits Basic;
        public ulong ReadOperations, WriteOperations, OtherOperations, ReadBytes, WriteBytes, OtherBytes;
        public UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemory, PeakJobMemory;
    }

    public static void EnableKillOnClose(SafeFileHandle job)
    {
        const uint JobObjectExtendedLimitInformation = 9, JobObjectLimitKillOnJobClose = 0x2000;
        var limits = new ExtendedLimits { Basic = new BasicLimits { LimitFlags = JobObjectLimitKillOnJobClose } };
        if (!SetInformationJobObject(job, JobObjectExtendedLimitInformation, ref limits, Marshal.SizeOf<ExtendedLimits>()))
            throw new System.ComponentModel.Win32Exception();
    }

    public static void StopAndWait(SafeFileHandle job)
    {
        if (!TerminateJobObject(job, 1)) throw new System.ComponentModel.Win32Exception();
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            const uint JobObjectBasicAccountingInformation = 1;
            if (!QueryInformationJobObject(job, JobObjectBasicAccountingInformation, out var info,
                                           Marshal.SizeOf<Accounting>(), IntPtr.Zero))
                throw new System.ComponentModel.Win32Exception();
            if (info.ActiveProcesses == 0) return;
            if (elapsed.Elapsed.TotalSeconds >= 10) throw new TimeoutException("VSTest job did not drain.");
            System.Threading.Thread.Sleep(25);
        }
    }
'@
}

$source = (Get-Item -LiteralPath $TestDirectory).FullName
$configName = 'TinyHarness.Tests.runtimeconfig.json'
foreach ($name in $configName, 'TinyHarness.Tests.dll', 'TinyHarness.RuntimeTempSlotTestHost.exe') {
    if (![IO.File]::Exists((Join-Path $source $name))) { throw "Missing $name in $source" }
}
Assert-PlainDirectory $source
if (Get-ChildItem -LiteralPath $source -Force -Recurse -Attributes ReparsePoint) {
    throw "Test output contains reparse points in $source"
}

$handshake = 'Sdk_HandshakesAndCalls_WithLiteralArgumentsAndAnIsolatedEnvironment'
$approval = 'ApprovedLocalProcess_PublishesAllowedToolAndStillRequiresCallApproval'
$filter = "FullyQualifiedName=TinyHarness.Tests.McpStdioProcessTransportTests.$handshake|" +
          "FullyQualifiedName=TinyHarness.Tests.McpSessionIntegrationTests.$approval"
$before = @(Get-PersistentPath)
$temp = [IO.Directory]::CreateDirectory((Join-Path (Split-Path $PSScriptRoot) '.tmp')).FullName
Assert-PlainDirectory $temp
if (($temp + '\').StartsWith($source.TrimEnd('\') + '\', [StringComparison]::OrdinalIgnoreCase)) {
    throw 'Test output must not contain the temporary workspace.'
}
$root = Join-Path $temp "mcp-stdio-$([guid]::NewGuid().ToString('N'))"
$failure = $null
$job = $process = $null
$assigned = $false
$null = New-Item -ItemType Directory -Path $root
try {
    Write-Host "Disposable MCP test output, temporary data and results under $root"
    $copy = Join-Path $root 'bin'
    Copy-Item -LiteralPath $source -Destination $copy -Recurse -Force
    $config = Join-Path $copy $configName
    $options = Get-Content -LiteralPath $config -Raw | ConvertFrom-Json -AsHashtable
    $properties = $options.runtimeOptions.configProperties
    if ($properties['MSTest.EnableParentProcessQuery'] -isnot [bool]) {
        throw 'Expected a Boolean MSTest.EnableParentProcessQuery in the test runtimeconfig.'
    }
    $properties['MSTest.EnableParentProcessQuery'] = $false
    $options | ConvertTo-Json -Depth 100 | Set-Content -LiteralPath $config

    # 先将等待输入的启动进程挂入 Job，再经 stdin 传递参数，避免 VSTest 在跟踪前派生后代。
    $dotnet = (Get-Command dotnet.exe -CommandType Application | Select-Object -First 1).Source
    $start = [Diagnostics.ProcessStartInfo]::new((Join-Path $PSHOME 'pwsh.exe'))
    $start.WorkingDirectory = $copy
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardInput = $true
    foreach ($option in '-NoLogo', '-NoProfile', '-NonInteractive', '-Command') { $start.ArgumentList.Add($option) }
    $start.ArgumentList.Add(@'
        $ErrorActionPreference = 'Stop'
        $command = [Console]::ReadLine() | ConvertFrom-Json
        $invoke = [Diagnostics.ProcessStartInfo]::new($command.dotnet, [string[]]$command.arguments)
        $invoke.CreateNoWindow = $true
        $runner = [Diagnostics.Process]::Start($invoke)
        $runner.WaitForExit()
        exit $runner.ExitCode
'@)
    $start.Environment.Clear()
    foreach ($key in 'SystemRoot', 'Path', 'ComSpec', 'USERPROFILE', 'DOTNET_ROOT', 'ProgramFiles') {
        $value = [Environment]::GetEnvironmentVariable($key)
        if ($value) { $start.Environment[$key] = $value }
    }
    $directories = 'TEMP', 'DOTNET_CLI_HOME', 'APPDATA', 'LOCALAPPDATA',
                   'TINYHARNESS_USER_CONFIG_DIR', 'TINYHARNESS_SESSION_STORE_DIR'
    foreach ($key in $directories) {
        $start.Environment[$key] = [IO.Directory]::CreateDirectory((Join-Path $root $key)).FullName
    }
    $start.Environment['TMP'] = $start.Environment['TEMP']
    $start.Environment['DOTNET_ADD_GLOBAL_TOOLS_TO_PATH'] = '0'
    $start.Environment['DOTNET_GENERATE_ASPNET_CERTIFICATE'] = '0'
    $start.Environment['DOTNET_CLI_TELEMETRY_OPTOUT'] = '1'
    $start.Environment['DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE'] = 'true'
    $start.Environment['DOTNET_NOLOGO'] = '1'
    $arguments = 'vstest', './TinyHarness.Tests.dll', "/TestCaseFilter:$filter",
                 "/ResultsDirectory:$root", '/Logger:trx;LogFileName=run.trx'
    $command = @{ dotnet = $dotnet; arguments = $arguments } | ConvertTo-Json -Compress -EscapeHandling EscapeNonAscii
    $job = [TinyHarness.McpTestJob]::CreateJobObjectW([IntPtr]::Zero, [IntPtr]::Zero)
    if ($job.IsInvalid) { throw [ComponentModel.Win32Exception]::new() }
    # 外层 PowerShell 被强制终止时无法执行 finally，由系统在关闭最后一个 Job 句柄时回收进程树。
    [TinyHarness.McpTestJob]::EnableKillOnClose($job)
    $process = [Diagnostics.Process]::Start($start)
    $assigned = [TinyHarness.McpTestJob]::AssignProcessToJobObject($job, $process.SafeHandle)
    if (!$assigned) { throw [ComponentModel.Win32Exception]::new() }
    $process.StandardInput.WriteLine($command)
    $process.StandardInput.Close()
    # 轮询使 Ctrl+C 也能及时进入清理路径。
    $elapsed = [Diagnostics.Stopwatch]::StartNew()
    while (!$process.WaitForExit(200)) {
        if ($elapsed.Elapsed.TotalSeconds -ge $TimeoutSeconds) { throw "VSTest exceeded $TimeoutSeconds seconds." }
    }
    if ($process.ExitCode -ne 0) { throw "VSTest failed with exit code $($process.ExitCode)." }

    # VSTest 在筛选未命中时也可能返回 0，必须核对实际通过的参数项。
    [xml]$trx = Get-Content -LiteralPath (Join-Path $root 'run.trx') -Raw
    $results = @($trx.TestRun.Results.UnitTestResult)
    $expected = @($handshake, "$approval(ChatCompletions,True)", "$approval(Responses,False)")
    if ($results.Count -ne 3 -or $results.Where({ $_.outcome -ne 'Passed' }).Count -or
        (Compare-Object $expected $results.testName -CaseSensitive)) {
        throw 'Expected the handshake and both MCP approval cases to pass.'
    }
    $results.testName
} catch {
    $failure = $_
    throw
} finally {
    try {
        try {
            if ($assigned) {
                [TinyHarness.McpTestJob]::StopAndWait($job)
            } elseif ($process) {
                # 尚未传递参数，只需确认等待输入的启动进程退出。
                $process.StandardInput.Close()
                if (!$process.WaitForExit(10000)) { throw 'VSTest launcher did not exit.' }
            }
        } finally {
            if ($process) { $process.Dispose() }
            if ($job) { $job.Dispose() }
        }
        Assert-PlainDirectory $temp
        Assert-PlainDirectory $root
        if ((Resolve-Path -LiteralPath $root).Path -ne $root -or
            (Get-ChildItem -LiteralPath $root -Recurse -Force -Attributes ReparsePoint)) {
            throw "Unsafe cleanup path, retained $root"
        }
        Remove-Item -LiteralPath $root -Recurse -Force
    } catch {
        $message = "Cleanup failed, check retained workspace $root. $_"
        if (!$failure) { throw $message }
        Write-Warning $message
    } finally {
        if (Compare-Object $before @(Get-PersistentPath) -CaseSensitive) {
            if (!$failure) { throw 'Persistent PATH changed during the test.' }
            Write-Warning 'Persistent PATH changed during the test.'
        }
    }
}
