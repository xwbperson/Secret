param(
    [ValidateSet('Debug', 'Release')][string]$Configuration = 'Release',
    [string]$DotNet,
    [string]$Source,
    [switch]$Publish
)

$ErrorActionPreference = 'Stop'
if (-not $DotNet) {
    $secretLocalSdk = Join-Path ([IO.Path]::GetTempPath()) 'Secret-BuildTools\sdk10\dotnet.exe'
    if (Test-Path -LiteralPath $secretLocalSdk -PathType Leaf) {
        $DotNet = $secretLocalSdk
    } else {
        $DotNet = (Get-Command dotnet -ErrorAction Stop).Source
    }
}
$DotNet = (Resolve-Path -LiteralPath $DotNet).Path

$secretNativeSources = [ordered]@{
    'argon2.dll' = 'Argon2 reference implementation'
    'libsodium.dll' = 'libsodium'
    'pdfium.dll' = 'PDFium'
    'secretwebp.dll' = 'Secret wrapper for libwebp'
    'vcruntime140.dll' = 'Microsoft Visual C++ runtime'
}
foreach ($secretDependency in $secretNativeSources.Keys) {
    if (-not (Test-Path -LiteralPath (Join-Path $PSScriptRoot ('native\' + $secretDependency)) -PathType Leaf)) {
        throw "缺少随项目提供的 x64 原生库 $secretDependency"
    }
}

$secretSourceOptions = @()
if ($Source) { $secretSourceOptions = @('--source', (Resolve-Path -LiteralPath $Source).Path) }

function Assert-PublishDirectory([string]$Path, [string]$Parent) {
    $resolved = [IO.Path]::GetFullPath($Path)
    if ([IO.Path]::GetDirectoryName($resolved) -ne $Parent) { throw "发布目录超出项目产物路径 $Path" }
    if (Test-Path -LiteralPath $resolved) {
        $item = Get-Item -LiteralPath $resolved -Force
        if (-not $item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw "发布路径必须是普通目录 $Path"
        }
    }
}

Push-Location -LiteralPath $PSScriptRoot
$secretStaging = $null
$secretPromoted = $false
$secretPrevious = $null
$secretMovedPrevious = $false
try {
    $secretSdkVersion = & $DotNet --version
    if ($LASTEXITCODE -ne 0 -or $secretSdkVersion -notmatch '^10[.]') {
        throw '需要 .NET 10 SDK。可通过 -DotNet 指定 dotnet.exe 的位置。'
    }
    if (-not $Publish) {
        & $DotNet build 'Secret.slnx' --configuration $Configuration @secretSourceOptions
        if ($LASTEXITCODE -ne 0) { throw 'Secret 构建失败。' }
        return
    }

    if ($Configuration -eq 'Debug') {
        $secretPackageName = 'Secret-win-x64-debug'
        $secretSymbolOptions = @('-p:DebugType=portable', '-p:DebugSymbols=true')
    } else {
        $secretPackageName = 'Secret-win-x64'
        $secretSymbolOptions = @('-p:DebugType=None', '-p:DebugSymbols=false')
    }
    $secretArtifacts = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot 'artifacts'))
    Assert-PublishDirectory $secretArtifacts ([IO.Path]::GetFullPath($PSScriptRoot))
    $null = [IO.Directory]::CreateDirectory($secretArtifacts)
    $secretOutput = Join-Path $secretArtifacts $secretPackageName
    Assert-PublishDirectory $secretOutput $secretArtifacts
    $secretBuildId = [Guid]::NewGuid().ToString('N')
    $secretStaging = Join-Path $secretArtifacts ('.secret-publish-' + $secretBuildId)
    $secretPrevious = Join-Path $secretArtifacts ('.secret-previous-' + $secretBuildId)
    Assert-PublishDirectory $secretStaging $secretArtifacts
    Assert-PublishDirectory $secretPrevious $secretArtifacts
    & $DotNet publish 'Secret.App\Secret.App.csproj' --configuration $Configuration --runtime win-x64 --self-contained false --output $secretStaging -p:AppHostDotNetSearch=AppRelative -p:AppHostRelativeDotNet=runtime @secretSymbolOptions @secretSourceOptions
    if ($LASTEXITCODE -ne 0) { throw 'Secret 发布失败。' }

    $secretSdkRoot = Split-Path -Path $DotNet -Parent
    $secretShared = Join-Path $secretSdkRoot 'shared'
    $secretCore = Join-Path $secretShared 'Microsoft.NETCore.App'
    $secretDesktop = Join-Path $secretShared 'Microsoft.WindowsDesktop.App'
    $secretVersion = Get-ChildItem -LiteralPath $secretCore -Directory |
        Where-Object { $_.Name -match '^10\.\d+\.\d+$' -and (Test-Path -LiteralPath (Join-Path $secretDesktop $_.Name) -PathType Container) } |
        Sort-Object { [version]$_.Name } -Descending |
        Select-Object -First 1 -ExpandProperty Name
    if (-not $secretVersion) { throw 'SDK 目录缺少成对的 x64 .NET 10 核心和桌面运行时。' }

    $secretRuntime = Join-Path $secretStaging 'runtime'
    $secretFxrRelative = 'host\fxr\' + $secretVersion
    foreach ($secretRelative in @($secretFxrRelative, ('shared\Microsoft.NETCore.App\' + $secretVersion), ('shared\Microsoft.WindowsDesktop.App\' + $secretVersion))) {
        $secretOrigin = Join-Path $secretSdkRoot $secretRelative
        $secretTarget = Join-Path $secretRuntime $secretRelative
        $null = [IO.Directory]::CreateDirectory($secretTarget)
        Get-ChildItem -LiteralPath $secretOrigin | Copy-Item -Destination $secretTarget -Recurse -Force
    }
    Copy-Item -LiteralPath $DotNet -Destination (Join-Path $secretRuntime 'dotnet.exe')
    foreach ($secretLicense in @('LICENSE.txt', 'ThirdPartyNotices.txt')) {
        $secretOrigin = Join-Path $secretSdkRoot $secretLicense
        if (Test-Path -LiteralPath $secretOrigin -PathType Leaf) {
            Copy-Item -LiteralPath $secretOrigin -Destination (Join-Path $secretRuntime $secretLicense)
        }
    }

    $secretExecutable = Get-Item -LiteralPath (Join-Path $secretStaging 'Secret.exe')
    $secretManifest = [ordered]@{
        version = $secretExecutable.VersionInfo.ProductVersion
        configuration = $Configuration
        platform = 'win-x64'
        sdk = $secretSdkVersion
        desktopRuntime = $secretVersion
        native = @(
            foreach ($secretDependency in $secretNativeSources.Keys) {
                $secretLibrary = Get-Item -LiteralPath (Join-Path $secretStaging $secretDependency)
                [ordered]@{
                    file = $secretDependency
                    component = $secretNativeSources[$secretDependency]
                    source = 'native/' + $secretDependency
                    fileVersion = $secretLibrary.VersionInfo.FileVersion
                }
            }
        )
        sha256 = [ordered]@{}
    }
    foreach ($secretFile in (Get-ChildItem -LiteralPath $secretStaging -File -Recurse | Sort-Object FullName)) {
        $secretRelative = [IO.Path]::GetRelativePath($secretStaging, $secretFile.FullName).Replace('\', '/')
        $secretManifest.sha256[$secretRelative] = (Get-FileHash -LiteralPath $secretFile.FullName -Algorithm SHA256).Hash
    }
    $secretManifest | ConvertTo-Json -Depth 5 |
        Set-Content -LiteralPath (Join-Path $secretStaging 'release-manifest.json') -Encoding UTF8

    if (Test-Path -LiteralPath $secretOutput) {
        Assert-PublishDirectory $secretOutput $secretArtifacts
        $secretVaultData = Get-ChildItem -LiteralPath $secretOutput -File -Recurse -Force |
            Where-Object { $_.Name -eq 'workspace.header' -or $_.Extension -eq '.secretbackup' } |
            Select-Object -First 1
        if ($secretVaultData) { throw '发布目录内存在工作区数据或备份，请先保管到独立位置。' }
        [IO.Directory]::Move($secretOutput, $secretPrevious)
        $secretMovedPrevious = $true
    }
    try {
        [IO.Directory]::Move($secretStaging, $secretOutput)
        $secretPromoted = $true
    } catch {
        if ($secretMovedPrevious -and -not (Test-Path -LiteralPath $secretOutput)) {
            [IO.Directory]::Move($secretPrevious, $secretOutput)
            $secretMovedPrevious = $false
        }
        throw
    }
    Get-Item -LiteralPath (Join-Path $secretOutput 'Secret.exe') | Select-Object FullName,Length
} finally {
    try {
        if ($secretStaging -and (Test-Path -LiteralPath $secretStaging)) {
            Assert-PublishDirectory $secretStaging $secretArtifacts
            Remove-Item -LiteralPath $secretStaging -Recurse -Force
        }
        if ($secretPromoted -and $secretMovedPrevious -and (Test-Path -LiteralPath $secretPrevious)) {
            Assert-PublishDirectory $secretPrevious $secretArtifacts
            Remove-Item -LiteralPath $secretPrevious -Recurse -Force
        }
    } finally { Pop-Location }
}
