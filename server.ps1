param(
    [int]$Port = 17890,
    [string]$ScriptName = ""
)

$ErrorActionPreference = "Stop"
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8

$webRoot = Join-Path $PSScriptRoot "web"
$clashDir = Join-Path $env:APPDATA "io.github.clash-verge-rev.clash-verge-rev"
$serverSource = Join-Path $PSScriptRoot "src\ClashMonitorServer.cs"

if (-not (Test-Path $serverSource)) {
    throw "未找到核心服务源码: $serverSource"
}

$csharpCode = [System.IO.File]::ReadAllText($serverSource, [System.Text.Encoding]::UTF8)
Add-Type -TypeDefinition $csharpCode -ReferencedAssemblies @("System.Web.Extensions", "System.ServiceProcess")

$server = New-Object ClashMonitorServer($Port, $webRoot, $clashDir, $ScriptName)
try {
    $server.Start()
} finally {
    $server.Stop()
}
