param(
    [string]$ClashDir = "",
    [switch]$ApplyMerge,
    [switch]$SkipProfileScriptScan,
    [switch]$SkipMigrateRules,
    [switch]$RestartClash,
    [switch]$DryRun,
    [string[]]$ExcludeCidrs = @(),
    [string]$RawBaseUrl = "https://raw.githubusercontent.com/SwufeNinja/clash-llm/main"
)

$ErrorActionPreference = "Stop"
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12

function Write-Info($msg) { Write-Host "[INFO] $msg" -ForegroundColor Cyan }
function Write-Ok($msg)   { Write-Host "[OK]   $msg" -ForegroundColor Green }
function Write-Warn($msg) { Write-Host "[WARN] $msg" -ForegroundColor Yellow }

function Resolve-ClashDir([string]$ExplicitDir) {
    if (-not [string]::IsNullOrWhiteSpace($ExplicitDir)) {
        if (-not (Test-Path $ExplicitDir)) {
            throw "指定的 Clash 目录不存在: $ExplicitDir"
        }
        return (Resolve-Path $ExplicitDir).Path
    }

    $candidates = @(
        (Join-Path $env:APPDATA "io.github.clash-verge-rev.clash-verge-rev"),
        (Join-Path $env:APPDATA "clash-verge")
    )
    foreach ($dir in $candidates) {
        if (Test-Path (Join-Path $dir "profiles")) {
            return $dir
        }
    }
    foreach ($dir in $candidates) {
        if (Test-Path $dir) {
            return $dir
        }
    }
    throw "未自动找到 Clash Verge 配置目录（已检查: $($candidates -join ', ')）。请用 -ClashDir 手动指定。"
}

function Load-TemplateContent([string]$RelativePath) {
    $baseDir = if ($PSScriptRoot) { $PSScriptRoot } else { (Get-Location).Path }
    $localPath = Join-Path $baseDir $RelativePath
    if (Test-Path $localPath) {
        Write-Info "读取本地模板: $localPath"
        return [System.IO.File]::ReadAllText($localPath, [System.Text.Encoding]::UTF8)
    }

    $urlPath = $RelativePath -replace '\\', '/'
    $url = "$($RawBaseUrl.TrimEnd('/'))/$urlPath"
    Write-Info "本地未找到 $RelativePath，正在从 GitHub 下载: $url"
    $wc = New-Object System.Net.WebClient
    try {
        $wc.Encoding = [System.Text.Encoding]::UTF8
        return $wc.DownloadString($url)
    } finally {
        $wc.Dispose()
    }
}

function Extract-MonitorCustomRules([string]$OldScriptContent) {
    if ([string]::IsNullOrWhiteSpace($OldScriptContent)) { return @() }

    $startMarker = "监控台自定义规则区"
    $endMarker = "Clash Monitor Rules End"
    $startIdx = $OldScriptContent.IndexOf($startMarker, [System.StringComparison]::OrdinalIgnoreCase)
    $endIdx = $OldScriptContent.IndexOf($endMarker, [System.StringComparison]::OrdinalIgnoreCase)
    if ($startIdx -lt 0 -or $endIdx -le $startIdx) { return @() }

    $section = $OldScriptContent.Substring($startIdx, $endIdx - $startIdx)
    $lines = $section -split "`r?`n"
    $migrated = New-Object System.Collections.Generic.List[string]

    foreach ($line in $lines) {
        $trimmed = $line.Trim()
        if ([string]::IsNullOrWhiteSpace($trimmed)) { continue }
        if ($trimmed.StartsWith("//") -or $trimmed.StartsWith("/*") -or $trimmed.StartsWith("*")) { continue }

        if ($trimmed -match '^`[^`]+`,?$') {
            $normalized = $trimmed
            # 将旧脚本里写死的节点变量自动迁移到动态 AI 组
            $normalized = $normalized -replace '\$\{(SG_NODE|US_NODE)\}', '${AI_PROXY}'
            if (-not $normalized.EndsWith(",")) { $normalized += "," }
            $migrated.Add("  $normalized")
        }
    }
    return $migrated.ToArray()
}

function Write-Utf8NoBom([string]$Path, [string]$Content) {
    $utf8NoBom = New-Object System.Text.UTF8Encoding($false)
    [System.IO.File]::WriteAllText($Path, $Content, $utf8NoBom)
}

function Backup-FileIfExists([string]$Path, [string]$Stamp) {
    if (Test-Path $Path) {
        $bakPath = "$Path.bak-$Stamp"
        Copy-Item -Path $Path -Destination $bakPath -Force
        Write-Info "已备份原文件: $bakPath"
        return $bakPath
    }
    return $null
}

function Get-NonCommentContentLength([string]$Text) {
    if ([string]::IsNullOrWhiteSpace($Text)) { return 0 }
    $lines = $Text -split "`r?`n"
    $sb = New-Object System.Text.StringBuilder
    foreach ($l in $lines) {
        $t = $l.Trim()
        if ($t.Length -gt 0 -and -not $t.StartsWith("#")) {
            [void]$sb.Append($t)
        }
    }
    return $sb.Length
}

function Extract-ExistingExcludeCidrs([string]$MergeText) {
    $cidrs = New-Object System.Collections.Generic.List[string]
    if ([string]::IsNullOrWhiteSpace($MergeText)) { return @() }

    $lines = $MergeText -split "`r?`n"
    $inExclude = $false
    foreach ($line in $lines) {
        if ($line -match '^\s*(?:inet4-)?route-exclude-address:\s*$') {
            $inExclude = $true
            continue
        }
        if ($inExclude) {
            if ($line -match '^\s*-\s*([0-9a-fA-F\.:/]+)\s*$') {
                $val = $Matches[1].Trim()
                if (-not $cidrs.Contains($val)) { $cidrs.Add($val) }
            } elseif ($line -match '^\s*[a-zA-Z0-9_-]+:') {
                $inExclude = $false
            }
        }
    }
    return $cidrs.ToArray()
}

# ==================== 主流程 ====================

$stamp = Get-Date -Format "yyyyMMdd-HHmmss"
$resolvedClashDir = Resolve-ClashDir $ClashDir
$profilesDir = Join-Path $resolvedClashDir "profiles"
if (-not (Test-Path $profilesDir)) {
    if ($DryRun) {
        Write-Info "[DryRun] 将创建目录: $profilesDir"
    } else {
        New-Item -ItemType Directory -Path $profilesDir -Force | Out-Null
    }
}

Write-Info "目标 Clash Verge 目录: $resolvedClashDir"
if ($DryRun) {
    Write-Warn "当前处于 DryRun 演练模式，不会实际写入任何文件。"
}

# 1. 部署零硬编码全局扩展脚本 Script.js
$scriptTemplate = Load-TemplateContent "clash-config\Script.js"
$targetScriptPath = Join-Path $profilesDir "Script.js"

if (-not $SkipMigrateRules -and (Test-Path $targetScriptPath)) {
    $oldScript = [System.IO.File]::ReadAllText($targetScriptPath, [System.Text.Encoding]::UTF8)
    $customRules = Extract-MonitorCustomRules $oldScript
    if ($customRules.Count -gt 0) {
        Write-Info "检测到原 Script.js 中有 $($customRules.Count) 条监控台自定义规则，将自动迁移保留。"
        $anchor = "  // === Clash Monitor Rules End ==="
        if ($scriptTemplate.Contains($anchor)) {
            $insertBlock = ($customRules -join "`n") + "`n"
            $scriptTemplate = $scriptTemplate.Replace($anchor, $insertBlock + $anchor)
        }
    }
}

if ($DryRun) {
    Write-Info "[DryRun] 将备份并覆盖写入: $targetScriptPath"
} else {
    Backup-FileIfExists $targetScriptPath $stamp | Out-Null
    Write-Utf8NoBom $targetScriptPath $scriptTemplate
    Write-Ok "已部署零硬编码全局扩展脚本: $targetScriptPath"
}

# 2. 扫描并清理可能卡死订阅的旧单订阅脚本（如 sA480pUYUhl0.js 等）
if (-not $SkipProfileScriptScan -and (Test-Path $profilesDir)) {
    $stubScript = "// Define main function (script entry)`n`nfunction main(config, profileName) {`n  return config;`n}`n"
    $otherJsFiles = Get-ChildItem -Path $profilesDir -Filter "*.js" -File | Where-Object {
        $_.Name -ne "Script.js" -and $_.Name -notlike "*.bak*"
    }
    $legacyPattern = '(SG_NODE|US_NODE|新加坡S01|美国S01|Antigravity\.exe|🔰\s*选择节点|myRules)'
    $cleanedCount = 0

    foreach ($jf in $otherJsFiles) {
        $text = [System.IO.File]::ReadAllText($jf.FullName, [System.Text.Encoding]::UTF8)
        if ($text -match $legacyPattern) {
            $cleanedCount++
            if ($DryRun) {
                Write-Warn "[DryRun] 发现含旧硬编码规则的单订阅脚本，将备份并重置为空模板: $($jf.Name)"
            } else {
                Backup-FileIfExists $jf.FullName $stamp | Out-Null
                Write-Utf8NoBom $jf.FullName $stubScript
                Write-Ok "已重置旧硬编码单订阅脚本（避免覆盖全局 Script.js）: $($jf.Name)"
            }
        }
    }
    if ($cleanedCount -eq 0) {
        Write-Info "未发现冲突的旧单订阅扩展脚本。"
    }
}

# 3. 处理全局覆写配置 Merge.yaml（默认仅在空白/缺失或显式传 -ApplyMerge 时写入，且保留已有局域网排除网段）
$targetMergePath = Join-Path $profilesDir "Merge.yaml"
$existingMergeText = if (Test-Path $targetMergePath) {
    [System.IO.File]::ReadAllText($targetMergePath, [System.Text.Encoding]::UTF8)
} else {
    ""
}
$mergeIsBlank = (Get-NonCommentContentLength $existingMergeText) -eq 0

if ($ApplyMerge -or $mergeIsBlank) {
    $mergeTemplate = Load-TemplateContent "clash-config\Merge.yaml"
    $cidrsToKeep = New-Object System.Collections.Generic.List[string]
    foreach ($c in (Extract-ExistingExcludeCidrs $existingMergeText)) {
        if (-not $cidrsToKeep.Contains($c)) { $cidrsToKeep.Add($c) }
    }
    foreach ($c in $ExcludeCidrs) {
        if (-not [string]::IsNullOrWhiteSpace($c) -and -not $cidrsToKeep.Contains($c.Trim())) {
            $cidrsToKeep.Add($c.Trim())
        }
    }

    $finalMerge = $mergeTemplate.TrimEnd() + "`n"
    if ($cidrsToKeep.Count -gt 0) {
        $finalMerge += "  route-exclude-address:`n"
        foreach ($c in $cidrsToKeep) { $finalMerge += "    - $c`n" }
        $ipv4Cidrs = @($cidrsToKeep | Where-Object { $_ -notmatch ':' })
        if ($ipv4Cidrs.Count -gt 0) {
            $finalMerge += "  inet4-route-exclude-address:`n"
            foreach ($c in $ipv4Cidrs) { $finalMerge += "    - $c`n" }
        }
    }

    if ($DryRun) {
        Write-Info "[DryRun] 将备份并更新: $targetMergePath"
    } else {
        Backup-FileIfExists $targetMergePath $stamp | Out-Null
        Write-Utf8NoBom $targetMergePath $finalMerge
        Write-Ok "已更新全局覆写模板: $targetMergePath"
    }
} else {
    Write-Info "保留本机已有的 Merge.yaml（如需覆盖为通用 TUN 模板，请加 -ApplyMerge 参数）。"
}

# 4. 检查 profiles.yaml 是否包含全局 Script 引用
$profilesYaml = Join-Path $resolvedClashDir "profiles.yaml"
if (Test-Path $profilesYaml) {
    $pyText = [System.IO.File]::ReadAllText($profilesYaml, [System.Text.Encoding]::UTF8)
    if ($pyText -notmatch '(?m)^\s*-\s*uid:\s*Script\b') {
        Write-Warn "profiles.yaml 中未检测到全局 Script 项，请确认 Clash Verge 版本已启用全局扩展脚本。"
    }
}

# 5. 如果本机有 Node，顺手做一次 JS 语法校验
$nodeCmd = Get-Command node -ErrorAction SilentlyContinue
if ($nodeCmd -and -not $DryRun) {
    & $nodeCmd.Source --check $targetScriptPath
    if ($LASTEXITCODE -eq 0) {
        Write-Ok "Script.js 语法校验通过 (node --check)。"
    } else {
        throw "Script.js 语法校验失败，请检查文件。"
    }
}

# 6. 可选：自动重启 Clash Verge 使新配置立即生效
if ($RestartClash) {
    if ($DryRun) {
        Write-Info "[DryRun] 将重启 Clash Verge 以立即生效。"
    } else {
        $clashProc = Get-Process -Name "clash-verge" -ErrorAction SilentlyContinue | Select-Object -First 1
        $clashExe = $null
        if ($clashProc -and $clashProc.Path) {
            $clashExe = $clashProc.Path
        } else {
            $exeCandidates = @(
                "C:\Program Files\Clash Verge\clash-verge.exe",
                (Join-Path $env:LOCALAPPDATA "Programs\Clash Verge\clash-verge.exe")
            )
            foreach ($cand in $exeCandidates) {
                if (Test-Path $cand) { $clashExe = $cand; break }
            }
        }

        if ($clashProc) {
            Write-Info "正在关闭 Clash Verge..."
            Stop-Process -Name "clash-verge" -Force -ErrorAction SilentlyContinue
            Start-Sleep -Milliseconds 1500
        }
        if ($clashExe) {
            Write-Info "正在重新启动 Clash Verge: $clashExe"
            Start-Process -FilePath $clashExe
            Write-Ok "Clash Verge 已重启，新规则与策略组（🚀 主代理 / 🤖 AI / Google）将自动生效。"
        } else {
            Write-Warn "未自动定位到 clash-verge.exe，请手动重新打开 Clash Verge。"
        }
    }
} else {
    Write-Host ""
    Write-Ok "部署完成！"
    Write-Host "下一步生效方式（二选一）：" -ForegroundColor White
    Write-Host "  1. 在 Clash Verge「订阅」页点当前订阅卡片右上角的 ↻ 刷新图标；" -ForegroundColor Gray
    Write-Host "  2. 或重新运行本脚本并加上 -RestartClash 自动重启 Clash Verge。" -ForegroundColor Gray
    Write-Host "生效后在「代理」页顶部即可看到 🚀 主代理 与 🤖 AI / Google（默认美国优先自动故障转移）。" -ForegroundColor Gray
}
