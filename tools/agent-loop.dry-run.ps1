function New-DryRunReview([string]$Reply) {
    switch ($Reply) {
        'invalid' { return '{"verdict":' }
        'unknown' { return '{"verdict":"MAYBE","findings":[]}' }
        'empty' { return '' }
        'empty-fail' { return '{"verdict":"FAIL","findings":[]}' }
        { $_ -in 'PASS', 'BLOCKED' } { return (@{ verdict = $Reply; findings = @() } | ConvertTo-Json -Compress) }
    }
    @{
        verdict = 'FAIL'
        findings = @(@{
            id = $Reply; severity = 'P1'; file = 'src/Core/Sample.cs'; location = 'Add, line 1'
            counterexample = 'SYNTHETIC_MARKER: client A, server B, Add seq 7 with (0, 3, 2, 4) ns'
            expected = 'ClockRegression'; actual = 'Ready'; invariant = 'T3 >= T2'
            regression_test = 'Assert ClockRegression and a null map for the same stamps'
        })
    } | ConvertTo-Json -Depth 5 -Compress
}

function New-DryRunEventStream([string]$Message) {
    $item = @{ type = 'item.completed'; item = @{ type = 'agent_message'; text = $Message } } |
        ConvertTo-Json -Depth 5 -Compress
    @($item, '{"type":"turn.completed"}') -join [Environment]::NewLine
}

function Invoke-AgentLoopDryRun([string]$Directory) {
    $cases = @(
        @{ Name = 'first-pass'; Replies = @('PASS'); Reason = 'ChecksPassed'; Verdict = 'PASS'; Trace = 'Astra,Build,Tests' }
        @{ Name = 'repair-pass'; Replies = @('defect-a', 'PASS'); Reason = 'ChecksPassed'; Verdict = 'PASS'
            Trace = 'Astra,Sol,Build,Tests,Astra,Build,Tests'; Publish = $true }
        @{ Name = 'repeat-fail'; Replies = @('defect-a', 'defect-a'); Reason = 'RepeatedDefect'; Verdict = 'FAIL'
            Trace = 'Astra,Sol,Build,Tests,Astra' }
        @{ Name = 'different-fail'; Replies = @('defect-a', 'defect-b'); Reason = 'RoundLimit'; Verdict = 'FAIL'
            Trace = 'Astra,Sol,Build,Tests,Astra' }
        @{ Name = 'two-repairs'; Rounds = 3; Replies = @('defect-a', 'defect-b', 'defect-c')
            Reason = 'RoundLimit'; Verdict = 'FAIL'; Trace = 'Astra,Sol,Build,Tests,Astra,Sol,Build,Tests,Astra' }
        @{ Name = 'one-round'; Rounds = 1; Replies = @('defect-a'); Reason = 'RoundLimit'; Verdict = 'FAIL'; Trace = 'Astra' }
        @{ Name = 'codex-error'; Replies = @('error'); Reason = 'AstraExecution'; Trace = 'Astra' }
        @{ Name = 'sol-error'; Replies = @('defect-a'); SolError = $true; Reason = 'SolExecution'; Trace = 'Astra,Sol' }
        @{ Name = 'turn-failed'; Replies = @('failed-turn'); Reason = 'AstraExecution'; Trace = 'Astra' }
        @{ Name = 'invalid-json'; Replies = @('invalid'); Reason = 'AstraResponse'; Trace = 'Astra' }
        @{ Name = 'unknown-verdict'; Replies = @('unknown'); Reason = 'AstraResponse'; Trace = 'Astra' }
        @{ Name = 'empty-message'; Replies = @('empty'); Reason = 'AstraResponse'; Trace = 'Astra' }
        @{ Name = 'fail-without-findings'; Replies = @('empty-fail'); Reason = 'AstraResponse'; Trace = 'Astra' }
        @{ Name = 'review-blocked'; Replies = @('BLOCKED'); Reason = 'ReviewBlocked'; Trace = 'Astra' }
        @{ Name = 'build-failed'; Replies = @('PASS'); FailCheck = 'Build'; Reason = 'BuildFailed'; Trace = 'Astra,Build' }
        @{ Name = 'tests-failed'; Replies = @('PASS'); FailCheck = 'Tests'; Reason = 'TestsFailed'; Trace = 'Astra,Build,Tests' }
        @{ Name = 'regression-failed'; Replies = @('defect-a', 'PASS'); FailCheck = 'Tests'; Reason = 'TestsFailed'
            Trace = 'Astra,Sol,Build,Tests' }
        @{ Name = 'no-regression-test'; Replies = @('defect-a'); NoRegressionTest = $true; Reason = 'MissingRegressionTest'
            Trace = 'Astra,Sol' }
        @{ Name = 'repair-outside-scope'; Replies = @('defect-a'); OutsideScope = $true; Reason = 'RepairOutsideScope'
            Trace = 'Astra,Sol' }
        @{ Name = 'dirty-start'; Replies = @(); DirtyAtStart = $true; Reason = 'OriginalTreeChanged'; Trace = '' }
        @{ Name = 'foreign-edit-during-sol'; Replies = @('defect-a'); DirtyDuringSol = $true
            Reason = 'OriginalTreeChanged'; Trace = 'Astra,Sol' }
        @{ Name = 'dirty-candidate'; Replies = @('PASS'); DirtyCandidate = $true; Reason = 'CandidateTreeChanged'; Trace = 'Astra' }
        @{ Name = 'foreign-edit-during-check'; Replies = @('PASS'); DirtyDuringCheck = $true
            Reason = 'OriginalTreeChanged'; Trace = 'Astra,Build' }
    )
    $results = foreach ($case in $cases) {
        $fixture = Join-Path $Directory $case.Name
        $repo = Join-Path $fixture 'repo'
        $reports = Join-Path $fixture 'reports'
        $null = New-Item -ItemType Directory -Path $repo, $reports, "$repo/src/Core", "$repo/tests/Core.Tests"
        $null = Invoke-LoopGit $repo @('init', '--quiet')
        $null = Invoke-LoopGit $repo @('config', 'user.name', 'Agent Loop DryRun')
        $null = Invoke-LoopGit $repo @('config', 'user.email', 'dryrun@example.invalid')
        $null = Invoke-LoopGit $repo @('config', 'commit.gpgsign', 'false')
        $null = Invoke-LoopGit $repo @('config', 'core.hooksPath', $reports)
        Set-Content -LiteralPath "$repo/src/Core/Sample.cs" -Value '// baseline fixture'
        Set-Content -LiteralPath "$repo/tests/Core.Tests/Fixture.cs" -Value '// baseline fixture'
        $null = Invoke-LoopGit $repo @('add', '--all')
        $null = Invoke-LoopGit $repo @('commit', '--quiet', '-m', 'Synthetic baseline')
        $initialHead = Invoke-LoopGit $repo @('rev-parse', 'HEAD')
        if ($case.DirtyAtStart) { Set-Content -LiteralPath "$repo/user.txt" -Value 'preserve' }

        $trace = [Collections.Generic.List[string]]::new()
        $replies = [Collections.Generic.Queue[string]]::new([string[]]$case.Replies)
        $state = @{ eachCounterexampleDelivered = $true; previousReview = ''; checkedPreviousIds = $false }
        $runModel = {
            param($role, $candidate, $prompt)
            $trace.Add($role)
            if ($role -eq 'Sol') {
                $state.eachCounterexampleDelivered = $state.eachCounterexampleDelivered -and
                    $prompt.Contains($state.previousReview)
                if ($case.SolError) { return @{ Code = 1; Text = 'synthetic execution error' } }
                Add-Content -LiteralPath "$candidate/src/Core/Sample.cs" -Value '// synthetic repair'
                if (-not $case.NoRegressionTest) {
                    Add-Content -LiteralPath "$candidate/tests/Core.Tests/Regression.cs" -Value '// synthetic regression'
                }
                if ($case.OutsideScope) { Set-Content -LiteralPath "$candidate/foreign.txt" -Value 'preserve' }
                if ($case.DirtyDuringSol) { Set-Content -LiteralPath "$repo/user.txt" -Value 'preserve' }
                return @{ Code = 0; Text = New-DryRunEventStream 'synthetic repair completed' }
            }
            if ($case.DirtyCandidate) { Set-Content -LiteralPath "$candidate/foreign.txt" -Value 'preserve' }
            $reply = $replies.Dequeue()
            if ($reply -eq 'error') { return @{ Code = 1; Text = 'synthetic execution error' } }
            if ($reply -eq 'failed-turn') { return @{ Code = 0; Text = '{"type":"turn.failed"}' } }
            if ($state.previousReview) { $state.checkedPreviousIds = $prompt.Contains('defect-a') }
            $state.previousReview = New-DryRunReview $reply
            return @{ Code = 0; Text = New-DryRunEventStream $state.previousReview }
        }
        $runCheck = {
            param($candidate, $check)
            $trace.Add($check)
            if ($case.DirtyDuringCheck) { Set-Content -LiteralPath "$repo/user.txt" -Value 'preserve' }
            if ($case.FailCheck -eq $check) { return 1 }
            return 0
        }
        $rounds = if ($case.Rounds) { $case.Rounds } else { 2 }
        $expectedVerdict = if ($case.Verdict) { $case.Verdict } else { 'BLOCKED' }
        $outcome = Invoke-AgentLoop $repo $reports $rounds 'SyncEstimator' $runModel $runCheck
        $newHead = Invoke-LoopGit $repo @('rev-parse', 'HEAD')
        $expectedForeignEdit = [bool]($case.DirtyAtStart -or $case.DirtyDuringSol -or $case.DirtyDuringCheck)
        $logs = Get-ChildItem -LiteralPath $reports -File | Get-Content -Raw
        $roundLogs = @(Get-ChildItem -LiteralPath $reports -Filter 'round-*.jsonl' -File)
        if ($outcome.verdict -ne $expectedVerdict -or $outcome.reason -ne $case.Reason -or
            ($trace -join ',') -ne $case.Trace -or ($replies.Count -gt 0 -and $case.Name -ne 'regression-failed') -or
            $outcome.published -ne [bool]$case.Publish -or
            ($newHead -ne $initialHead) -ne [bool]$case.Publish -or
            (Test-Path -LiteralPath "$repo/user.txt") -ne $expectedForeignEdit -or
            -not $state.eachCounterexampleDelivered -or
            ($outcome.rounds -gt 1 -and -not $state.checkedPreviousIds) -or
            ($logs -join '') -match 'SYNTHETIC_MARKER' -or $roundLogs.Count -ne $outcome.rounds) {
            Write-Host "DryRun $($case.Name): received $($outcome.verdict)/$($outcome.reason) [$($trace -join ',')]."
            Stop-AgentLoop 'DryRunAssertion'
        }
        Write-Host "DryRun $($case.Name): OK ($($outcome.verdict)/$($outcome.reason))"
        @{ scenario = $case.Name; verdict = $outcome.verdict; reason = $outcome.reason; calls = @($trace.ToArray()) }
    }
    @{ verdict = 'PASS'; scenarios = @($results) } | ConvertTo-Json -Depth 6 |
        Set-Content -LiteralPath (Join-Path $Directory 'summary.json')
}
