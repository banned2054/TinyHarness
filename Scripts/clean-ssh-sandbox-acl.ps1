<#
.SYNOPSIS
    Preview or remove Windows sandbox grants from a user's .ssh directory.

.DESCRIPTION
    Matches local Codex and TinyHarness sandbox groups and SIDs recorded in their cap_sid files.
    Removes matching Allow entries from .ssh and its contents, including inherited entries.
    The update preserves other entries, ownership, and inheritance settings on each object.
    Existing grants on parent directories can be inherited again if Windows reapplies inheritance.
    Linked objects inside .ssh are reported and skipped.
    Run in PowerShell as the user who owns the SSH files.

.PARAMETER Apply
    Write the listed changes. Omit this switch to preview.

.PARAMETER ProfilePath
    User profile containing .ssh. Defaults to the current Windows user's profile.

.PARAMETER AdditionalSandboxSid
    Confirmed sandbox SIDs that no longer appear in a cap_sid file.

.PARAMETER CapabilitySidFile
    Additional cap_sid files, for example from a custom sandbox home.

.EXAMPLE
    .\Scripts\clean-ssh-sandbox-acl.ps1

.EXAMPLE
    .\Scripts\clean-ssh-sandbox-acl.ps1 -Apply
#>
#Requires -Version 5.1
[CmdletBinding(SupportsShouldProcess = $true)]
param(
    [switch]$Apply,

    [string]$ProfilePath = [Environment]::GetFolderPath([Environment+SpecialFolder]::UserProfile),

    [ValidatePattern('^S-1-5-21-\d+-\d+-\d+-\d+$')]
    [string[]]$AdditionalSandboxSid = @(),

    [string[]]$CapabilitySidFile = @()
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Read-CapabilitySids {
    param([string]$Path)

    $content = ([string](Get-Content -Raw -Encoding UTF8 -LiteralPath $Path)).Trim()
    if (!$content) {
        return
    }
    if ($content -match $capabilitySidPattern) {
        return $content
    }

    $store = ConvertFrom-Json -InputObject $content
    if ($null -eq $store) {
        return
    }
    foreach ($name in @('workspace', 'readonly')) {
        $property = $store.PSObject.Properties[$name]
        if ($null -ne $property) {
            $property.Value
        }
    }
    foreach ($name in @('workspace_by_cwd', 'writable_root_by_path')) {
        $property = $store.PSObject.Properties[$name]
        if ($null -ne $property -and $null -ne $property.Value) {
            foreach ($entry in $property.Value.PSObject.Properties) {
                $entry.Value
            }
        }
    }
}

function Assert-UnlinkedPath {
    param([System.IO.FileSystemInfo]$Item)

    if ($Item.LinkType -eq 'HardLink') {
        throw "Cannot update a hard-linked object at $($Item.FullName)."
    }
    $current = $Item
    while ($null -ne $current) {
        if ($current.Attributes -band [System.IO.FileAttributes]::ReparsePoint) {
            throw "Cannot update a path containing a link at $($current.FullName)."
        }
        if ($current -is [System.IO.DirectoryInfo]) {
            $current = $current.Parent
        }
        else {
            $current = $current.Directory
        }
    }
}

function ConvertTo-DescriptorBytes {
    param([System.Security.AccessControl.RawSecurityDescriptor]$Descriptor)

    $buffer = [byte[]]::new($Descriptor.BinaryLength)
    $Descriptor.GetBinaryForm($buffer, 0)
    return ,$buffer
}

if ([Environment]::OSVersion.Platform -ne [PlatformID]::Win32NT) {
    throw 'This script requires Windows.'
}
if ([string]::IsNullOrWhiteSpace($ProfilePath)) {
    throw 'Could not determine the Windows user profile. Supply -ProfilePath.'
}

$profileItem = Get-Item -LiteralPath $ProfilePath -Force
if ($profileItem -isnot [System.IO.DirectoryInfo]) {
    throw "Expected a filesystem directory at $ProfilePath."
}
$sshPath = Join-Path $profileItem.FullName '.ssh'
try {
    $sshDirectory = Get-Item -LiteralPath $sshPath -Force
}
catch [System.Management.Automation.ItemNotFoundException] {
    Write-Host "No .ssh directory at $sshPath."
    return
}
if ($sshDirectory -isnot [System.IO.DirectoryInfo]) {
    throw "Expected a directory at $sshPath."
}
Assert-UnlinkedPath $sshDirectory

$sandboxSids = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
$groupAccounts = [System.Security.Principal.IdentityReferenceCollection]::new()
foreach ($group in @('CodexSandboxUsers', 'TinyHarnessUsers', 'TinyHarnessAuthUsers')) {
    $groupAccounts.Add([System.Security.Principal.NTAccount]::new([Environment]::MachineName, $group))
}
$sidType = [System.Security.Principal.SecurityIdentifier]
foreach ($principal in $groupAccounts.Translate($sidType, $false)) {
    if ($principal -is $sidType) {
        [void]$sandboxSids.Add($principal.Value)
    }
}

$localAppData = Join-Path $profileItem.FullName 'AppData\Local'
$defaultSidFiles = @(Join-Path $profileItem.FullName '.codex\cap_sid')
if (!$PSBoundParameters.ContainsKey('ProfilePath')) {
    $localAppData = [Environment]::GetFolderPath([Environment+SpecialFolder]::LocalApplicationData)
    if ($env:CODEX_HOME) {
        $defaultSidFiles += Join-Path $env:CODEX_HOME 'cap_sid'
    }
}
if ($localAppData) {
    $defaultSidFiles += Join-Path $localAppData 'tinyharness\windows-sandbox-home\cap_sid'
    $defaultSidFiles += Join-Path $localAppData 'tinyharness\windows-sandbox-tcp-loopback-home\cap_sid'
}
$capabilitySidPattern = '^S-1-5-21-\d+-\d+-\d+-\d+$'
$sidFiles = @($defaultSidFiles | Where-Object { Test-Path -LiteralPath $_ -PathType Leaf })
$capabilitySids = foreach ($file in (($sidFiles + $CapabilitySidFile) | Select-Object -Unique)) {
    try {
        Read-CapabilitySids -Path $file
    }
    catch {
        if ($CapabilitySidFile -contains $file) {
            throw
        }
        Write-Warning "Could not read sandbox SIDs from $file. $($_.Exception.Message)"
    }
}
foreach ($sid in (@($capabilitySids) + $AdditionalSandboxSid)) {
    if ($sid -match $capabilitySidPattern) {
        [void]$sandboxSids.Add([System.Security.Principal.SecurityIdentifier]::new($sid).Value)
    }
}

$pending = [System.Collections.Generic.Stack[System.IO.FileSystemInfo]]::new()
$pending.Push($sshDirectory)
$plan = @(
    while ($pending.Count -gt 0) {
        $item = $pending.Pop()
        if (($item.Attributes -band [System.IO.FileAttributes]::ReparsePoint) -or
            $item.LinkType -eq 'HardLink') {
            Write-Warning "Skipped linked object at $($item.FullName)."
            continue
        }
        if ($item -is [System.IO.DirectoryInfo]) {
            foreach ($child in (Get-ChildItem -LiteralPath $item.FullName -Force)) {
                $pending.Push($child)
            }
        }

        $before = (Get-Acl -LiteralPath $item.FullName).GetSecurityDescriptorBinaryForm()
        $descriptor = [System.Security.AccessControl.RawSecurityDescriptor]::new($before, 0)
        if ($null -eq $descriptor.DiscretionaryAcl) {
            continue
        }
        $removed = 0
        for ($i = $descriptor.DiscretionaryAcl.Count - 1; $i -ge 0; $i--) {
            $ace = $descriptor.DiscretionaryAcl[$i]
            if ($ace -is [System.Security.AccessControl.QualifiedAce] -and
                $ace.AceQualifier -eq [System.Security.AccessControl.AceQualifier]::AccessAllowed -and
                $ace.SecurityIdentifier -ne $descriptor.Owner -and
                $sandboxSids.Contains($ace.SecurityIdentifier.Value)) {
                $descriptor.DiscretionaryAcl.RemoveAce($i)
                $removed++
            }
        }
        if ($removed -eq 0) {
            continue
        }
        if ($descriptor.DiscretionaryAcl.Count -eq 0) {
            throw "Removing the sandbox entries would leave an empty ACL at $($item.FullName)."
        }
        [pscustomobject]@{
            Path = $item.FullName
            Before = [Convert]::ToBase64String($before)
            Expected = [Convert]::ToBase64String((ConvertTo-DescriptorBytes $descriptor))
            Descriptor = $descriptor
            Removed = $removed
        }
    }
)

if ($plan.Count -eq 0) {
    Write-Host "No matching sandbox Allow entries under $sshPath."
    return
}
foreach ($change in $plan) {
    Write-Host "$($change.Path) has $($change.Removed) matching Allow entries."
}
if (!$Apply) {
    Write-Host 'Preview only. Use -Apply to remove the listed entries.'
    return
}
if (!$PSCmdlet.ShouldProcess($sshPath, "Remove sandbox Allow entries on $($plan.Count) objects")) {
    return
}

if (!('TinyHarness.Scripts.SshDacl' -as [type])) {
    Add-Type -TypeDefinition @'
using System.ComponentModel;
using System.Runtime.InteropServices;

namespace TinyHarness.Scripts
{
    public static class SshDacl
    {
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetFileSecurityW(string path, uint information, [In] byte[] descriptor);

        public static void Write(string path, byte[] descriptor)
        {
            const uint DaclSecurityInformation = 4;
            if (!SetFileSecurityW(path, DaclSecurityInformation, descriptor))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }
        }
    }
}
'@
}

$applied = 0
foreach ($change in $plan) {
    Assert-UnlinkedPath (Get-Item -LiteralPath $change.Path -Force)
    $currentAcl = (Get-Acl -LiteralPath $change.Path).GetSecurityDescriptorBinaryForm()
    if ([Convert]::ToBase64String($currentAcl) -ne $change.Before) {
        throw "ACL changed since the scan at $($change.Path). Run the script again."
    }

    # SetFileSecurityW updates one object. Request the existing auto-inheritance flag
    # in the input descriptor so Windows retains it without rewriting descendants.
    $flags = $change.Descriptor.ControlFlags
    if ($flags -band [System.Security.AccessControl.ControlFlags]::DiscretionaryAclAutoInherited) {
        $change.Descriptor.SetFlags($flags -bor [System.Security.AccessControl.ControlFlags]::DiscretionaryAclAutoInheritRequired)
    }
    try {
        [TinyHarness.Scripts.SshDacl]::Write($change.Path, (ConvertTo-DescriptorBytes $change.Descriptor))
    }
    catch {
        throw "Could not update the ACL at $($change.Path). $($_.Exception.Message)"
    }
    $actualAcl = (Get-Acl -LiteralPath $change.Path).GetSecurityDescriptorBinaryForm()
    if ([Convert]::ToBase64String($actualAcl) -ne $change.Expected) {
        throw "ACL verification failed at $($change.Path)."
    }
    $applied += $change.Removed
}
Write-Host "Removed and verified $applied sandbox Allow entries under $sshPath."
