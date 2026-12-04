# 免安装版的应用内更新，由应用在「重启并更新」时启动（见 Services\AppUpdateService.cs）：
# 等应用退出，把解压好的新版本复制进程序目录，再重新打开应用。
# 只替换和新增新版本里有的文件，程序目录里的其他文件原样保留，比如网页登录数据 StarryUnrealManager.exe.WebView2。
# 被替换的旧文件先挪进 .update-backup，中途失败就挪回去，重新打开的还是旧版本。
param(
    [Parameter(Mandatory = $true)] [int] $ProcessId,
    [Parameter(Mandatory = $true)] [string] $Source,
    [Parameter(Mandatory = $true)] [string] $Target,
    [Parameter(Mandatory = $true)] [string] $Log
)

$ErrorActionPreference = 'Stop'
$backup = Join-Path $Target '.update-backup'
$replaced = New-Object System.Collections.Generic.List[string]
$added = New-Object System.Collections.Generic.List[string]

function Write-Log([string] $Message) {
    $line = '{0:yyyy-MM-dd HH:mm:ss} {1}' -f (Get-Date), $Message
    try { Add-Content -LiteralPath $Log -Value $line -Encoding UTF8 } catch { }
}

# 杀毒软件扫描刚写入的文件时会短暂占用，隔半秒重试
function Invoke-Retry([scriptblock] $Action) {
    for ($attempt = 1; ; $attempt++) {
        try { & $Action; return }
        catch {
            if ($attempt -ge 20) { throw }
            Start-Sleep -Milliseconds 500
        }
    }
}

try {
    Write-Log "等待进程 $ProcessId 退出后更新 $Target"
    Wait-Process -Id $ProcessId -Timeout 60 -ErrorAction SilentlyContinue
    if (Get-Process -Id $ProcessId -ErrorAction SilentlyContinue) {
        throw '应用 60 秒内没有退出'
    }

    if (Test-Path -LiteralPath $backup) {
        Remove-Item -LiteralPath $backup -Recurse -Force
    }
    $root = (Get-Item -LiteralPath $Source).FullName.TrimEnd('\') + '\'
    foreach ($file in Get-ChildItem -LiteralPath $Source -Recurse -File -Force) {
        $relative = $file.FullName.Substring($root.Length)
        $destination = Join-Path $Target $relative
        if (Test-Path -LiteralPath $destination -PathType Leaf) {
            $saved = Join-Path $backup $relative
            [void][System.IO.Directory]::CreateDirectory([System.IO.Path]::GetDirectoryName($saved))
            Invoke-Retry { [System.IO.File]::Move($destination, $saved) }
            $replaced.Add($relative)
        }
        else {
            [void][System.IO.Directory]::CreateDirectory([System.IO.Path]::GetDirectoryName($destination))
            $added.Add($relative)
        }
        Invoke-Retry { [System.IO.File]::Copy($file.FullName, $destination, $true) }
    }

    Remove-Item -LiteralPath $backup -Recurse -Force -ErrorAction SilentlyContinue
    Write-Log "更新完成：替换 $($replaced.Count) 个文件，新增 $($added.Count) 个"
}
catch {
    Write-Log "更新失败，还原旧版本：$($_.Exception.Message)"
    foreach ($relative in $added) {
        Remove-Item -LiteralPath (Join-Path $Target $relative) -Force -ErrorAction SilentlyContinue
    }
    foreach ($relative in $replaced) {
        $destination = Join-Path $Target $relative
        try {
            if (Test-Path -LiteralPath $destination) {
                [System.IO.File]::Delete($destination)
            }
            [System.IO.File]::Move((Join-Path $backup $relative), $destination)
        }
        catch {
            Write-Log "没能还原 ${relative}：$($_.Exception.Message)"
        }
    }
}

Start-Process -FilePath (Join-Path $Target 'StarryUnrealManager.exe') -WorkingDirectory $Target
