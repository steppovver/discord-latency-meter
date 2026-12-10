[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Control,
    [Parameter(Mandatory)][string]$LabRun,
    [Parameter(Mandatory)][string]$Output
)

$ErrorActionPreference = 'Stop'
$controlAnalysis = Get-Content -LiteralPath $Control -Raw | ConvertFrom-Json
$runFolder = (Resolve-Path -LiteralPath $LabRun).Path
$lab = Get-Content -LiteralPath (Join-Path $runFolder 'results.json') -Raw | ConvertFrom-Json
if (!$controlAnalysis.trialId -or !$lab.runId) {
    throw 'Expected a local lab-control analysis and a lab run with results.json.'
}

$trials = @(
    foreach ($trial in $lab.trials) {
        $id = ([guid]$trial.trialId).ToString('N')
        $analysisPath = Join-Path $runFolder "$id-analysis.json"
        $analysis = $null
        $samePlayback = $null
        if (Test-Path -LiteralPath $analysisPath -PathType Leaf) {
            $analysis = Get-Content -LiteralPath $analysisPath -Raw | ConvertFrom-Json
            if ($analysis.runId -ne $lab.runId -or $analysis.trialId -ne $trial.trialId) {
                throw "Analysis belongs to a different trial: $analysisPath"
            }
            if ($controlAnalysis.a.playbackWaveSha256 -and $analysis.a.playbackWaveSha256) {
                $samePlayback = $controlAnalysis.a.playbackWaveSha256 -eq $analysis.a.playbackWaveSha256 -and
                    $controlAnalysis.a.playbackVolumePercent -eq $analysis.a.playbackVolumePercent
            }
        }
        [ordered]@{
            trialId = $trial.trialId
            samePlaybackAsControl = $samePlayback
            offlineAnalysis = $analysis
        }
    }
)

$report = [ordered]@{
    schemaVersion = 1
    purpose = 'DSP field comparison. PCM offsets are not measured A to B latency.'
    control = $controlAnalysis
    lab = $lab
    trialAnalyses = $trials
}
$json = $report | ConvertTo-Json -Depth 40
$path = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Output)
$stream = [System.IO.File]::Open($path, [System.IO.FileMode]::CreateNew)
try {
    $writer = [System.IO.StreamWriter]::new($stream)
    try { $writer.WriteLine($json) } finally { $writer.Dispose() }
} finally {
    $stream.Dispose()
}
Write-Output "Saved $path"
