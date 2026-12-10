param(
    [Parameter(Mandatory)]
    [string] $TokenFile,
    [switch] $NoCompression,
    [switch] $VerifyPublic
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$tokenPath = (Resolve-Path -LiteralPath $TokenFile).Path
if ([IO.File]::ReadAllText($tokenPath).Trim() -cnotmatch '^[A-Za-z0-9_-]{32,}$') {
    throw 'The token file must contain the current DelayMeter server token.'
}

$compression = (-not $NoCompression).ToString().ToLowerInvariant()
$stage = Join-Path $root "artifacts/publish-$([guid]::NewGuid().ToString('N'))"
$project = Join-Path $root 'src/Client/Client.csproj'
dotnet publish $project -c Release -r win-x64 --self-contained true "-p:DelayMeterReleaseTokenFile=$tokenPath" `
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true "-p:EnableCompressionInSingleFile=$compression" `
    -p:DebugType=None -p:DebugSymbols=false -p:NuGetLockFilePath=packages.win-x64.lock.json -p:RestoreLockedMode=true -o $stage
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

$files = @(Get-ChildItem -LiteralPath $stage -Force)
if ($files.Count -ne 1 -or $files[0].Name -ne 'DelayMeter.exe') {
    throw 'The single-file publish directory must contain exactly DelayMeter.exe.'
}
$exe = $files[0].FullName
& $exe self-test
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

if ($VerifyPublic) {
    $profile = [IO.Directory]::CreateTempSubdirectory('delaymeter-release-check-')
    $previous = @{}
    try {
        foreach ($variable in @('DLM_SERVER', 'DLM_TOKEN', 'DLM_LAB_CODE', 'LOCALAPPDATA')) {
            $previous[$variable] = [Environment]::GetEnvironmentVariable($variable)
            Remove-Item -LiteralPath "Env:$variable" -ErrorAction SilentlyContinue
        }
        $env:LOCALAPPDATA = $profile.FullName
        $connected = $false
        for ($attempt = 0; $attempt -lt 3 -and -not $connected; $attempt++) {
            $output = @('0', '5', '0') | & $exe
            $connected = $LASTEXITCODE -eq 0 -and
                ($output -join [Environment]::NewLine).Contains('Подключение к серверу работает.')
        }
        if (-not $connected) {
            $output | Write-Host
            throw 'The published EXE could not open the public lobby using its embedded defaults.'
        }
        'Public lobby passed with a clean profile and no DLM environment overrides.'
    }
    finally {
        foreach ($variable in $previous.Keys) {
            if ($null -eq $previous[$variable]) {
                Remove-Item -LiteralPath "Env:$variable" -ErrorAction SilentlyContinue
            } else {
                Set-Item -LiteralPath "Env:$variable" -Value $previous[$variable]
            }
        }
        $profile.Delete()
    }
}

$name = if ($NoCompression) { 'DelayMeter-uncompressed.exe' } else { 'DelayMeter.exe' }
$destination = Join-Path $root "artifacts/$name"
[IO.File]::Move($exe, $destination, $true)
[IO.Directory]::Delete($stage)
Get-Item -LiteralPath $destination | Select-Object Name, Length
