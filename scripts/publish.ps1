<#
.SYNOPSIS
Builds the Native AOT executable and packages it for Claude Code and Claude Desktop.

.DESCRIPTION
Publishes gemini-sidekick.exe for Windows, copies it into the Claude Code plugin directory,
and creates the Claude Desktop extension bundle (artifacts\gemini-sidekick.mcpb).

.PARAMETER Runtime
The .NET runtime identifier to publish for.

.PARAMETER SkipTests
Skips the integration tests.
#>
[CmdletBinding()]
param(
    [string]$Runtime = 'win-x64',
    [switch]$SkipTests
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$artifacts = Join-Path $root 'artifacts'
$publish = Join-Path $artifacts "publish\$Runtime"
$exe = Join-Path $publish 'gemini-sidekick.exe'

if (-not $SkipTests) {
    dotnet test (Join-Path $root 'GeminiSidekick.slnx')
    if ($LASTEXITCODE -ne 0) { throw 'The tests failed.' }
}

# The vcvarsall.bat of Visual Studio 2026 calls vswhere.exe by name. When vswhere.exe isn't on
# PATH, the error text ends up in the linker path that the Native AOT targets build, and the
# link step fails with exit code 123.
$vsInstaller = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer'
if ((Test-Path (Join-Path $vsInstaller 'vswhere.exe')) -and -not (Get-Command vswhere.exe -ErrorAction SilentlyContinue)) {
    $env:Path = "$vsInstaller;$env:Path"
}

dotnet publish (Join-Path $root 'src\GeminiSidekick') -c Release -r $Runtime -o $publish
if ($LASTEXITCODE -ne 0) { throw 'The Native AOT publish failed. It requires the "Desktop development with C++" workload of Visual Studio.' }

# Claude Code plugin: the manifest starts the executable from plugin\server.
$pluginServer = Join-Path $root 'plugin\server'
New-Item -ItemType Directory -Force -Path $pluginServer | Out-Null
try {
    Copy-Item $exe $pluginServer -Force
}
catch {
    throw "Could not replace $pluginServer\gemini-sidekick.exe. Close Claude Code or disable the plugin, then run the script again."
}

# Claude Desktop extension: an .mcpb file is a zip archive with manifest.json at its root.
$staging = Join-Path $artifacts 'mcpb'
if (Test-Path $staging) { Remove-Item $staging -Recurse -Force }
New-Item -ItemType Directory -Force -Path (Join-Path $staging 'server') | Out-Null
Copy-Item (Join-Path $root 'mcpb\manifest.json') $staging
Copy-Item $exe (Join-Path $staging 'server')

$bundle = Join-Path $artifacts 'gemini-sidekick.mcpb'
if (Test-Path $bundle) { Remove-Item $bundle -Force }
Add-Type -AssemblyName System.IO.Compression.FileSystem
[System.IO.Compression.ZipFile]::CreateFromDirectory($staging, $bundle)

$size = '{0:N1} MB' -f ((Get-Item $exe).Length / 1MB)
Write-Host ''
Write-Host "Executable:         $exe ($size)"
Write-Host "Claude Code plugin: $(Join-Path $root 'plugin')"
Write-Host "Claude Desktop:     $bundle"
