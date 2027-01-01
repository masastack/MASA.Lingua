$ErrorActionPreference = 'Stop'

$projectPath = Join-Path (Split-Path $PSScriptRoot -Parent) 'src/MASA.Lingua.Server'
if (-not (Test-Path $projectPath)) {
    throw "找不到 Host 项目目录：$projectPath"
}

function ConvertFrom-SecureStringInput([SecureString]$secure) {
    $bstr = [Runtime.InteropServices.Marshal]::SecureStringToBSTR($secure)
    try {
        return [Runtime.InteropServices.Marshal]::PtrToStringBSTR($bstr)
    }
    finally {
        [Runtime.InteropServices.Marshal]::ZeroFreeBSTR($bstr)
    }
}

function Read-SecretValue([string]$prompt) {
    # PowerShell 5.1 的 Read-Host -AsSecureString 在重定向 stdin 时会阻塞，管道输入时改走标准输入流
    if ([Console]::IsInputRedirected) {
        $line = [Console]::In.ReadLine()
        $secure = New-Object System.Security.SecureString
        if ($null -ne $line) {
            foreach ($ch in $line.ToCharArray()) { $secure.AppendChar($ch) }
        }
        return $secure
    }
    return Read-Host $prompt -AsSecureString
}

function Read-TextInput([string]$prompt) {
    if ([Console]::IsInputRedirected) {
        return [Console]::In.ReadLine()
    }
    return Read-Host $prompt
}

function Set-UserSecret([string]$key, [string]$value) {
    # 通过 ProcessStartInfo 传参，避免 PowerShell 5.1/7 原生命令参数传递差异导致 JSON/连接串引号丢失
    $escapedValue = $value -replace '(\\*)"', '$1$1\"'
    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = 'dotnet'
    $psi.Arguments = "user-secrets set `"$key`" `"$escapedValue`" --project `"$projectPath`""
    $psi.UseShellExecute = $false
    $proc = [System.Diagnostics.Process]::Start($psi)
    $proc.WaitForExit()
    return $proc.ExitCode
}

function Set-UserSecretOrThrow([string]$key, [string]$value) {
    $code = Set-UserSecret $key $value
    if ($code -ne 0) {
        throw "写入 $key 失败（退出码 $code）"
    }
    Write-Host "已写入 $key" -ForegroundColor Green
}

Write-Host '== 配置 MASA.Lingua 本地开发密钥（.NET User Secrets，不进入项目目录与 Git） ==' -ForegroundColor Cyan

$wroteAny = $false

$redisHost = Read-TextInput '请输入 DCC Redis 主机（输入后继续填写端口、库号与密码；仅离线 Auth:Authority 模式可留空跳过）'
if (-not [string]::IsNullOrWhiteSpace($redisHost)) {
    $redisPortText = [string](Read-TextInput '请输入 DCC Redis 端口（1-65535）')
    $redisPort = 0
    if (-not [int]::TryParse($redisPortText, [ref]$redisPort) -or $redisPort -lt 1 -or $redisPort -gt 65535) {
        throw "DCC Redis 端口无效：$redisPortText"
    }

    $redisDbText = [string](Read-TextInput '请输入 DCC Redis 数据库编号（非负整数）')
    $redisDb = -1
    if (-not [int]::TryParse($redisDbText, [ref]$redisDb) -or $redisDb -lt 0) {
        throw "DCC Redis 数据库编号无效：$redisDbText"
    }

    $secureRedisPassword = Read-SecretValue '请输入 DCC Redis 密码（输入不回显；无密码直接回车）'
    $redisPassword = if ($secureRedisPassword.Length -gt 0) { ConvertFrom-SecureStringInput $secureRedisPassword } else { '' }
    $redisJson = [ordered]@{
        RedisHost = $redisHost.Trim()
        RedisPort = $redisPort
        RedisDb = $redisDb
        RedisPassword = $redisPassword
    } | ConvertTo-Json -Compress
    $redisPassword = $null
    Set-UserSecretOrThrow 'REDIS' $redisJson
    $redisJson = $null
    $wroteAny = $true
}

$secureConfigObjectSecret = Read-SecretValue '请输入 DCC_SECRET（输入不回显；仅离线 Auth:Authority 模式可留空跳过）'
if ($secureConfigObjectSecret.Length -gt 0) {
    $dccSecret = ConvertFrom-SecureStringInput $secureConfigObjectSecret
    Set-UserSecretOrThrow 'DCC_SECRET' $dccSecret
    $dccSecret = $null
    $wroteAny = $true
}

$secureConnectionString = Read-SecretValue '可选：输入设计时/离线调试用的 PostgreSQL 连接串（输入不回显；直接回车跳过）'
if ($secureConnectionString.Length -gt 0) {
    $connectionString = ConvertFrom-SecureStringInput $secureConnectionString
    Set-UserSecretOrThrow 'Lingua:Database:ConnectionString' $connectionString
    $connectionString = $null
    $wroteAny = $true
}

Write-Host ''
Write-Host '当前已配置的密钥键名：' -ForegroundColor Cyan
dotnet user-secrets list --project $projectPath | ForEach-Object { ($_ -split ' = ')[0] }

if (-not $wroteAny) {
    Write-Host '未输入任何值，未写入配置。' -ForegroundColor Yellow
} else {
    Write-Host '配置完成。DCC 在线模式由公共配置提供数据库连接串，本地仅在离线调试或 dotnet ef 时需要 Lingua:Database:ConnectionString。' -ForegroundColor Cyan
}
