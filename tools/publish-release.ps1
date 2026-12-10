[CmdletBinding(DefaultParameterSetName = 'Public')]
param(
    [Parameter(Mandatory, ParameterSetName = 'Private')]
    [string] $TokenFile,
    [Parameter(Mandatory, ParameterSetName = 'Private')]
    [string] $Server,
    [switch] $NoCompression
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$privateBuild = $PSCmdlet.ParameterSetName -eq 'Private'
$tokenPath = ''
if ($privateBuild) {
    $tokenPath = (Resolve-Path -LiteralPath $TokenFile).Path
    if ([IO.File]::ReadAllText($tokenPath).Trim() -cnotmatch '^[A-Za-z0-9_-]{32,}$') {
        throw 'The token file must contain the current DelayMeter server token.'
    }
    $uri = $null
    if (-not [Uri]::TryCreate($Server, [UriKind]::Absolute, [ref] $uri) -or
        ($uri.Scheme -ne 'wss' -and -not ($uri.Scheme -eq 'ws' -and $uri.IsLoopback)) -or
        $uri.AbsolutePath -ne '/' -or $uri.Query -or $uri.Fragment -or $uri.UserInfo) {
        throw 'Provide a base wss://host[:port] address, or a ws:// loopback address for local tests.'
    }
    $Server = $uri.AbsoluteUri
}

$compression = (-not $NoCompression).ToString().ToLowerInvariant()
$stage = Join-Path $root "artifacts/publish-$([guid]::NewGuid().ToString('N'))"
$build = Join-Path $stage 'build'
$publish = Join-Path $stage 'publish'
$project = Join-Path $root 'src/Client/Client.csproj'
dotnet publish $project -c Release -r win-x64 --self-contained true --artifacts-path $build `
    "-p:DelayMeterReleaseTokenFile=$tokenPath" "-p:DelayMeterReleaseServer=$Server" `
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true "-p:EnableCompressionInSingleFile=$compression" `
    -p:DebugType=None -p:DebugSymbols=false -p:NuGetLockFilePath=packages.win-x64.lock.json -p:RestoreLockedMode=true -o $publish
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

$files = @(Get-ChildItem -LiteralPath $publish -Force)
if ($files.Count -ne 1 -or $files[0].Name -ne 'DelayMeter.exe') {
    throw 'The single-file publish directory must contain exactly DelayMeter.exe.'
}
$exe = $files[0].FullName
& $exe self-test
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

$flavor = if ($privateBuild) { 'private' } else { 'public' }
$name = if ($NoCompression) { 'DelayMeter-uncompressed.exe' } else { 'DelayMeter.exe' }
$destination = Join-Path $root "artifacts/$flavor/$name"
[IO.Directory]::CreateDirectory((Split-Path -Parent $destination)) | Out-Null
[IO.File]::Move($exe, $destination, $true)
# The staging directory was created for this invocation under the repository's artifacts directory.
$checkedStage = (Resolve-Path -LiteralPath $stage).Path
$artifacts = (Resolve-Path -LiteralPath (Join-Path $root 'artifacts')).Path
if ((Split-Path -Parent $checkedStage) -ne $artifacts -or
    (Split-Path -Leaf $checkedStage) -cnotmatch '^publish-[0-9a-f]{32}$') {
    throw 'Unexpected staging directory.'
}
Remove-Item -LiteralPath $checkedStage -Recurse -Force
Get-Item -LiteralPath $destination | Select-Object Name, Length
