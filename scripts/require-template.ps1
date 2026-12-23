# Shared check for -SkipTemplateInstall.
#
# Dot-source it before removing or creating a site:
#     . (Join-Path $PSScriptRoot "require-template.ps1") -Major $VersionMajor
#
# Umbraco.Templates is installed once for the whole machine and shared by every version line and
# worktree, so the installed version can be another major than this branch needs.

param(
    [Parameter(Mandatory = $true)]
    [int]$Major
)

$previousLanguage = $env:DOTNET_CLI_UI_LANGUAGE
$env:DOTNET_CLI_UI_LANGUAGE = "en"
$installedTemplates = dotnet new uninstall 2>&1 | Out-String
$env:DOTNET_CLI_UI_LANGUAGE = $previousLanguage

$installedVersion = if ($installedTemplates -match '(?m)^\s*Umbraco\.Templates\s*\r?\n\s*Version:\s*(\S+)') { $matches[1] } else { "none" }
if (($installedVersion -split '\.')[0] -ne "$Major") {
    # Not 'exit': in a dot-sourced script that only ends this file, and the caller carries on.
    throw "This branch needs Umbraco.Templates v$Major, but the installed version is: $installedVersion. Run this again without -SkipTemplateInstall to install the right one."
}
