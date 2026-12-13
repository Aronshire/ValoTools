param(
    [string]$SignThumbprint = $env:VALOTOOLS_SIGN_THUMBPRINT,
    [string]$SignSubjectName = $env:VALOTOOLS_SIGN_SUBJECT,
    [string]$SignPfxPath = $env:VALOTOOLS_SIGN_PFX,
    [string]$SignPfxPassword = $env:VALOTOOLS_SIGN_PFX_PASSWORD,
    [string]$TimestampUrl = $(if ($env:VALOTOOLS_TIMESTAMP_URL) { $env:VALOTOOLS_TIMESTAMP_URL } else { 'http://time.certum.pl' }),
    [switch]$SkipPublish,
    [switch]$SkipInstaller,
    [switch]$RequireSignature
)

$ErrorActionPreference = 'Stop'
$projectRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$env:DOTNET_CLI_HOME = Join-Path $projectRoot '.dotnet'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'

function Resolve-SignToolPath {
    $fromCommand = Get-Command signtool.exe -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($fromCommand) { return $fromCommand.Source }

    $kitsRoot = Join-Path ${env:ProgramFiles(x86)} 'Windows Kits\10\bin'
    if (Test-Path -LiteralPath $kitsRoot) {
        $candidate = Get-ChildItem -LiteralPath $kitsRoot -Directory |
            Where-Object { $_.Name -match '^\d+\.' } |
            Sort-Object { [version]$_.Name } -Descending |
            ForEach-Object { Join-Path $_.FullName 'x64\signtool.exe' } |
            Where-Object { Test-Path -LiteralPath $_ } |
            Select-Object -First 1
        if ($candidate) { return $candidate }
    }
    throw 'Windows SDK signtool.exe bulunamadı. Windows 10/11 SDK (Signing Tools) kurulu olduğundan emin olun.'
}

function Escape-InnoQuote([string]$value) {
    return $value.Replace('$', '$$').Replace('"', '$q')
}

function Assert-ValidAuthenticode([string]$filePath, [bool]$allowUnknownRoot = $false) {
    $signature = Get-AuthenticodeSignature -LiteralPath $filePath
    if ($signature.Status -eq 'Valid') { return }
    if ($allowUnknownRoot -and $signature.SignerCertificate -and $signature.Status -eq 'UnknownError') { return }
    throw "Authenticode imza doğrulaması başarısız ($($signature.Status)): $filePath"
}

$signingEnabled = -not [string]::IsNullOrWhiteSpace($SignThumbprint) -or
                  -not [string]::IsNullOrWhiteSpace($SignSubjectName) -or
                  -not [string]::IsNullOrWhiteSpace($SignPfxPath)

if ($RequireSignature -and -not $signingEnabled) {
    throw 'RequireSignature etkin ancak imzalama parametresi (SignThumbprint, SignSubjectName veya SignPfxPath) verilmedi.'
}

$signToolExe = $null
$signCommonArgs = @()
$innoSignSpec = $null

if ($signingEnabled) {
    $signToolExe = Resolve-SignToolPath
    $signCommonArgs = @('sign', '/fd', 'sha256')
    if (-not [string]::IsNullOrWhiteSpace($TimestampUrl)) {
        $signCommonArgs += @('/tr', $TimestampUrl, '/td', 'sha256')
    }

    if (-not [string]::IsNullOrWhiteSpace($SignPfxPath)) {
        $resolvedPfx = (Resolve-Path -LiteralPath $SignPfxPath).Path
        $signCommonArgs += @('/f', $resolvedPfx)
        if (-not [string]::IsNullOrWhiteSpace($SignPfxPassword)) {
            $signCommonArgs += @('/p', $SignPfxPassword)
        }
    }
    elseif (-not [string]::IsNullOrWhiteSpace($SignThumbprint)) {
        $cleanThumbprint = ($SignThumbprint -replace '\s+', '')
        $signCommonArgs += @('/sha1', $cleanThumbprint)
    }
    elseif (-not [string]::IsNullOrWhiteSpace($SignSubjectName)) {
        $signCommonArgs += @('/n', $SignSubjectName)
    }

    $escapedTool = Escape-InnoQuote $signToolExe
    $escapedArgs = ($signCommonArgs | ForEach-Object {
        $escaped = Escape-InnoQuote $_
        if ($escaped -match '\s') { "`$q$escaped`$q" } else { $escaped }
    }) -join ' '
    $innoSignSpec = "/Svalosign=`$q$escapedTool`$q $escapedArgs `$f"
}

function Invoke-SignFiles([string[]]$files) {
    if (-not $signingEnabled) { return }
    foreach ($file in $files) {
        if (-not (Test-Path -LiteralPath $file)) {
            throw "İmzalanacak dosya bulunamadı: $file"
        }
        & $signToolExe @signCommonArgs $file
        if ($LASTEXITCODE -ne 0) {
            throw "signtool imzalama hatası ($LASTEXITCODE): $file"
        }
        Assert-ValidAuthenticode -filePath $file -allowUnknownRoot:(-not $RequireSignature)
    }
}

Push-Location $projectRoot
try {
    [xml]$project = Get-Content (Join-Path $projectRoot 'ValoTools.csproj')
    $projectVersion = [string]$project.Project.PropertyGroup.Version
    $installerSource = Get-Content (Join-Path $PSScriptRoot 'ValoTools.iss') -Raw
    $versionMatch = [regex]::Match($installerSource, '(?m)^#define AppVersion "([^"]+)"\r?$')
    if (-not $versionMatch.Success -or $versionMatch.Groups[1].Value -ne $projectVersion) {
        throw 'Proje ve kurulum sürüm numaraları eşleşmiyor.'
    }

    $selfContainedDir = Join-Path $projectRoot 'publish\ValoTools\win-x64'
    $appDistribution = Join-Path $projectRoot "dist\ValoTools-$projectVersion"

    if (-not $SkipPublish) {
        dotnet publish ValoTools.csproj -c Release -r win-x64 --self-contained true `
            -p:PublishSingleFile=false -p:DebugType=None -p:DebugSymbols=false `
            -o $selfContainedDir
        if ($LASTEXITCODE -ne 0) { throw 'ValoTools yayını başarısız oldu.' }

        if (Test-Path -LiteralPath $appDistribution) {
            $distRoot = [System.IO.Path]::GetFullPath((Join-Path $projectRoot 'dist')).TrimEnd('\') + '\'
            $appDistributionFullPath = [System.IO.Path]::GetFullPath($appDistribution)
            if (-not $appDistributionFullPath.StartsWith($distRoot, [System.StringComparison]::OrdinalIgnoreCase)) {
                throw 'Taşınabilir uygulama yolu dist klasörünün dışında.'
            }
            Remove-Item -LiteralPath $appDistributionFullPath -Recurse -Force
        }
        dotnet publish ValoTools.csproj -c Release -r win-x64 --self-contained false `
            -p:PublishSingleFile=false -p:DebugType=None -p:DebugSymbols=false `
            -o $appDistribution
        if ($LASTEXITCODE -ne 0) { throw 'Taşınabilir ValoTools yayını başarısız oldu.' }

        Invoke-SignFiles @(
            (Join-Path $selfContainedDir 'ValoTools.dll'),
            (Join-Path $selfContainedDir 'ValoTools.exe'),
            (Join-Path $appDistribution 'ValoTools.dll'),
            (Join-Path $appDistribution 'ValoTools.exe')
        )
    }

    if (-not $SkipInstaller) {
        if (-not (Test-Path -LiteralPath (Join-Path $selfContainedDir 'ValoTools.exe'))) {
            throw "Kurulum derlemesi için yayın klasörü bulunamadı: $selfContainedDir"
        }

        $compilerCandidates = @(
            (Join-Path $projectRoot '.tools\InnoSetup\ISCC.exe'),
            (Join-Path ${env:ProgramFiles} 'Inno Setup 7\ISCC.exe'),
            (Join-Path ${env:ProgramFiles(x86)} 'Inno Setup 7\ISCC.exe')
        )
        $compiler = $compilerCandidates | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
        if (-not $compiler) { throw 'Inno Setup 7 ISCC.exe bulunamadı.' }

        $isccArgs = @('--quiet-progress')
        if ($signingEnabled) {
            $isccArgs += '/DUseSignTool=1'
            $isccArgs += $innoSignSpec
        }
        $isccArgs += (Join-Path $PSScriptRoot 'ValoTools.iss')

        & $compiler @isccArgs
        if ($LASTEXITCODE -ne 0) { throw 'Kurulum dosyası derlenemedi.' }

        $setupOutput = Join-Path $projectRoot "dist\ValoTools-Setup-$projectVersion.exe"
        if ($signingEnabled -or $RequireSignature) {
            Assert-ValidAuthenticode -filePath $setupOutput -allowUnknownRoot:(-not $RequireSignature)
        }
    }
}
finally {
    Pop-Location
}
