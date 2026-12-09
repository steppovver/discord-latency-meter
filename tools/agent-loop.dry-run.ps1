function New-DryRunReview([string]$Reply) {
    switch ($Reply) {
        'invalid' { return '{"verdict":' }
        'unknown' { return '{"verdict":"MAYBE","findings":[]}' }
        'empty' { return '' }
        'empty-fail' { return '{"verdict":"FAIL","findings":[]}' }
        { $_ -in 'PASS', 'BLOCKED' } { return (@{ verdict = $Reply; findings = @() } | ConvertTo-Json -Compress) }
    }
    $evidence = $Reply
    if ($Reply -eq 'renamed-a') { $evidence = 'defect-a' }
    $id = $Reply
    if ($Reply -eq 'changed-a') { $id = 'defect-a' }
    $counterexample = "SYNTHETIC_MARKER: $evidence, client A, server B, Add seq 7 with (0, 3, 2, 4) ns"
    if ($Reply -eq 'sensitive') { $counterexample = 'Authorization: Bearer synthetic-do-not-record' }
    @{
        verdict = 'FAIL'
        findings = @(@{
            id = $id; severity = 'P1'; file = 'src/Core/Sample.cs'; location = 'Add, line 1'
            counterexample = $counterexample
            expected = 'ClockRegression'; actual = 'Ready'; invariant = "$evidence requires T3 >= T2"
            regression_test = 'Assert ClockRegression and a null map for the same stamps'
        })
    } | ConvertTo-Json -Depth 5 -Compress
}

function New-DryRunEventStream([string]$Message) {
    $item = @{ type = 'item.completed'; item = @{ type = 'agent_message'; text = $Message } } |
        ConvertTo-Json -Depth 5 -Compress
    @($item, '{"type":"turn.completed"}') -join [Environment]::NewLine
}

function Test-DryRunLiveEvents([string]$Directory) {
    $script = Join-Path $Directory 'synthetic-stream.ps1'
    $acknowledgment = Join-Path $Directory 'stream-ack'
    Set-Content -LiteralPath $script -Value @'
param([string]$Acknowledgment)
[Console]::WriteLine('{"type":"item.started","item":{"type":"command_execution","command":"synthetic-do-not-record"}}')
$deadline = [DateTime]::UtcNow.AddSeconds(5)
while (-not (Test-Path -LiteralPath $Acknowledgment) -and [DateTime]::UtcNow -lt $deadline) {
    Start-Sleep -Milliseconds 50
}
if (-not (Test-Path -LiteralPath $Acknowledgment)) { exit 1 }
[Console]::Error.WriteLine('synthetic-do-not-record')
[Console]::WriteLine('{"type":"turn.completed"}')
'@
    $progress = [Collections.Generic.List[string]]::new()
    $result = Invoke-LocalTool pwsh $Directory @('-NoProfile', '-File', $script, $acknowledgment) -TimeoutSeconds 10 -OnLine {
        param($line)
        $display = Show-ModelEvent $line 'Astra' 7 6>&1
        $progress.Add([string]$display)
        if ($display -like '*started a command') {
            $null = New-Item -ItemType File -Path $acknowledgment
        }
    }
    if ($result.Code -ne 0 -or $progress.Count -ne 2 -or
        $progress[0] -cne '[Round 7] Astra: started a command' -or
        $progress[1] -cne '[Round 7] Astra: completed work' -or
        $result.Text -notmatch 'turn.completed') { Stop-AgentLoop 'DryRunLiveEvents' }
    Write-Host 'DryRun live-events: OK'
    @{ scenario = 'live-events'; verdict = 'PASS'; reason = 'StreamedBeforeExit'; calls = @() }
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
        @{ Name = 'renamed-defect'; Replies = @('defect-a', 'renamed-a'); Reason = 'RepeatedDefect'; Verdict = 'FAIL'
            Trace = 'Astra,Sol,Build,Tests,Astra'; Delta = @('', 'renamed-a', '') }
        @{ Name = 'same-id-new-evidence'; Replies = @('defect-a', 'changed-a'); Reason = 'RoundLimit'; Verdict = 'FAIL'
            Trace = 'Astra,Sol,Build,Tests,Astra'; Delta = @('defect-a', '', 'defect-a') }
        @{ Name = 'sensitive-review'; Replies = @('sensitive'); Reason = 'SensitiveReview'; Trace = 'Astra' }
        @{ Name = 'resume-round-limit'; Replies = @('defect-a', 'defect-b'); ResumeReplies = @('PASS'); ResumeRounds = 1
            Reason = 'ChecksPassed'; Verdict = 'PASS'; Trace = 'Astra,Sol,Build,Tests,Astra,Astra,Build,Tests'; Publish = $true
            Delta = @('defect-b', '', '') }
        @{ Name = 'resume-legacy-tooling-advance'; Replies = @('defect-a', 'defect-b'); ResumeReplies = @('PASS')
            Legacy = $true; Advance = 'README.md'; Reason = 'ChecksPassed'; Verdict = 'PASS'; Publish = $true
            Trace = 'Astra,Sol,Build,Tests,Astra,Astra,Build,Tests' }
        @{ Name = 'resume-unattempted-defect'; Replies = @('defect-a', 'defect-b'); ResumeReplies = @('defect-b', 'PASS')
            Reason = 'ChecksPassed'; Verdict = 'PASS'; Publish = $true
            Trace = 'Astra,Sol,Build,Tests,Astra,Astra,Sol,Build,Tests,Astra,Build,Tests' }
        @{ Name = 'resume-after-two-repairs'; Rounds = 3; Replies = @('defect-a', 'defect-b', 'defect-c')
            ResumeReplies = @('defect-c', 'PASS'); Reason = 'ChecksPassed'; Verdict = 'PASS'; Publish = $true
            Trace = 'Astra,Sol,Build,Tests,Astra,Sol,Build,Tests,Astra,Astra,Sol,Build,Tests,Astra,Build,Tests' }
        @{ Name = 'resume-repaired-defect'; Replies = @('defect-a', 'defect-b'); ResumeReplies = @('renamed-a')
            Reason = 'RepeatedDefect'; Verdict = 'FAIL'; Trace = 'Astra,Sol,Build,Tests,Astra,Astra' }
        @{ Name = 'resume-new-round-limit'; Replies = @('defect-a', 'defect-b'); ResumeReplies = @('defect-b'); ResumeRounds = 1
            Reason = 'RoundLimit'; Verdict = 'FAIL'; Trace = 'Astra,Sol,Build,Tests,Astra,Astra' }
        @{ Name = 'resume-wrong-head'; Replies = @('defect-a', 'defect-b'); ResumeReplies = @()
            Candidate = 'Head'; Reason = 'CandidateTreeChanged'; Trace = 'Astra,Sol,Build,Tests,Astra' }
        @{ Name = 'resume-dirty-candidate'; Replies = @('defect-a', 'defect-b'); ResumeReplies = @()
            Candidate = 'Dirty'; Reason = 'CandidateTreeChanged'; Trace = 'Astra,Sol,Build,Tests,Astra' }
        @{ Name = 'resume-source-drift'; Replies = @('defect-a', 'defect-b'); ResumeReplies = @()
            Advance = 'src/Core/Sample.cs'; Reason = 'ResumeHistoryChanged'; Trace = 'Astra,Sol,Build,Tests,Astra' }
        @{ Name = 'resume-source-branch'; Replies = @('defect-a', 'defect-b'); ResumeReplies = @()
            NewBranch = $true; Reason = 'ResumeSourceChanged'; Trace = 'Astra,Sol,Build,Tests,Astra' }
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
        $state = @{ eachCounterexampleDelivered = $true; previousReview = ''; checkedPreviousIds = $false
            resumeRound = 0; resumeReviewHead = ''; resumePrompt = ''; checkedHead = '' }
        $runModel = {
            param($role, $candidate, $prompt, $round)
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
            if ($round -eq $state.resumeRound) {
                $state.resumeReviewHead = Invoke-LoopGit $candidate @('rev-parse', 'HEAD')
                $state.resumePrompt = $prompt
            }
            if ($reply -eq 'error') { return @{ Code = 1; Text = 'synthetic execution error' } }
            if ($reply -eq 'failed-turn') { return @{ Code = 0; Text = '{"type":"turn.failed"}' } }
            if ($round -eq 2) { $state.checkedPreviousIds = $prompt.Contains('defect-a') }
            $state.previousReview = New-DryRunReview $reply
            return @{ Code = 0; Text = New-DryRunEventStream $state.previousReview }
        }
        $runCheck = {
            param($candidate, $check)
            $trace.Add($check)
            $state.checkedHead = Invoke-LoopGit $candidate @('rev-parse', 'HEAD')
            if ($case.DirtyDuringCheck) { Set-Content -LiteralPath "$repo/user.txt" -Value 'preserve' }
            if ($case.FailCheck -eq $check) { return 1 }
            return 0
        }
        $rounds = if ($case.Rounds) { $case.Rounds } else { 2 }
        $expectedVerdict = if ($case.Verdict) { $case.Verdict } else { 'BLOCKED' }
        $outcome = Invoke-AgentLoop $repo $reports $rounds 'SyncEstimator' $runModel $runCheck
        $expectedSource = $initialHead
        if ($case.ContainsKey('ResumeReplies')) {
            if ($outcome.reason -cne 'RoundLimit' -or -not $outcome.retainedWorktree -or
                $outcome.candidateCommit -ceq $initialHead -or (Invoke-LoopGit $repo @('rev-parse', 'HEAD')) -cne $initialHead) {
                Stop-AgentLoop 'DryRunResumeSetup'
            }
            $candidateHead = $outcome.candidateCommit
            $state.resumeRound = $outcome.rounds + 1
            $candidateTree = Join-Path $reports 'worktree'
            if ($case.Legacy) {
                foreach ($oldReview in @('review-1.json', 'review-2.json', 'report-1.md')) {
                    Remove-Item -LiteralPath (Join-Path $reports $oldReview)
                }
                $legacy = [ordered]@{}
                foreach ($key in @('verdict', 'reason', 'rounds', 'repairs', 'maxRounds', 'published', 'scope',
                    'retainedWorktree', 'initialCommit', 'candidateCommit')) { $legacy[$key] = $outcome[$key] }
                $legacy | ConvertTo-Json | Set-Content -LiteralPath "$reports/summary.json"
            }
            $oldSummary = (Get-FileHash -LiteralPath "$reports/summary.json").Hash
            $oldReports = @(Get-ChildItem -LiteralPath $reports -File | Where-Object Name -NE 'summary.json' | Get-FileHash)
            if ($case.Advance) {
                Add-Content -LiteralPath (Join-Path $repo $case.Advance) -Value 'synthetic source branch advance'
                $null = Invoke-LoopGit $repo @('add', '--', $case.Advance)
                $null = Invoke-LoopGit $repo @('commit', '-m', 'Synthetic source branch advance')
                $expectedSource = Invoke-LoopGit $repo @('rev-parse', 'HEAD')
            }
            if ($case.NewBranch) { $null = Invoke-LoopGit $repo @('switch', '-c', 'unrelated-source-branch') }
            if ($case.Candidate -eq 'Head') { $null = Invoke-LoopGit $candidateTree @('checkout', '--detach', $initialHead) }
            if ($case.Candidate -eq 'Dirty') { Set-Content -LiteralPath "$candidateTree/foreign.txt" -Value 'preserve' }
            $replies = [Collections.Generic.Queue[string]]::new([string[]]$case.ResumeReplies)
            $resumeRounds = if ($case.ResumeRounds) { $case.ResumeRounds } else { 2 }
            $outcome = Invoke-AgentLoop $repo $reports $resumeRounds 'SyncEstimator' $runModel $runCheck -Continue
            foreach ($old in $oldReports) {
                if ((Get-FileHash -LiteralPath $old.Path).Hash -cne $old.Hash) { Stop-AgentLoop 'DryRunReportOverwritten' }
            }
            $summarySnapshot = if ($outcome.newRounds) {
                "$reports/summary-before-round-$($state.resumeRound).json"
            } else { "$reports/summary.json" }
            if ((Get-FileHash -LiteralPath $summarySnapshot).Hash -cne $oldSummary -or
                -not (Test-Path -LiteralPath $candidateTree) -or
                ($outcome.newRounds -gt 0 -and $state.resumeReviewHead -cne $candidateHead) -or
                ($case.Candidate -eq 'Dirty' -and -not (Test-Path -LiteralPath "$candidateTree/foreign.txt"))) {
                Stop-AgentLoop 'DryRunResumePreservation'
            }
            if ($case.Legacy -and (-not $outcome.previousReviewDetailsMissing -or
                -not $state.resumePrompt.Contains('preceding response was not saved') -or
                $null -ne $outcome.comparisons[0].changes -or
                (Invoke-LoopGit $repo @('rev-parse', 'HEAD^1')) -cne $candidateHead -or
                (Invoke-LoopGit $repo @('rev-parse', 'HEAD^2')) -cne $expectedSource -or
                -not (Test-Path -LiteralPath "$repo/README.md"))) {
                Stop-AgentLoop 'DryRunLegacyResume'
            }
            if ($case.Name -eq 'resume-new-round-limit' -and
                ($outcome.newRounds -ne 1 -or $outcome.rounds -ne 3 -or $outcome.repairs -ne 1)) {
                Stop-AgentLoop 'DryRunResumeRoundLimit'
            }
            if ($case.Name -eq 'resume-after-two-repairs' -and
                ($outcome.newRounds -ne 2 -or $outcome.rounds -ne 5 -or $outcome.repairs -ne 3)) {
                Stop-AgentLoop 'DryRunResumeRoundLimit'
            }
        }
        $newHead = Invoke-LoopGit $repo @('rev-parse', 'HEAD')
        $expectedForeignEdit = [bool]($case.DirtyAtStart -or $case.DirtyDuringSol -or $case.DirtyDuringCheck)
        $logs = Get-ChildItem -LiteralPath $reports -File | Get-Content -Raw
        $roundLogs = @(Get-ChildItem -LiteralPath $reports -Filter 'round-*.jsonl' -File)
        $expectedLogs = if ($case.ContainsKey('ResumeReplies') -and -not $outcome.newRounds) { $rounds } else { $outcome.rounds }
        $delta = $case.Delta
        if ($case.Name -eq 'different-fail') { $delta = @('defect-a', '', 'defect-b') }
        if ($delta) {
            $changes = $outcome.comparisons[-1].changes
            if (($changes.fixed -join ',') -cne $delta[0] -or
                ($changes.remaining.currentId -join ',') -cne $delta[1] -or
                ($changes.new -join ',') -cne $delta[2]) { Stop-AgentLoop 'DryRunFindingComparison' }
        }
        if ($case.Name -eq 'different-fail') {
            $savedReview = Get-Content -LiteralPath "$reports/review-2.json" -Raw | ConvertFrom-Json -AsHashtable
            $savedSummary = Get-Content -LiteralPath "$reports/summary.json" -Raw | ConvertFrom-Json -AsHashtable
            if ($savedReview.findings[0].counterexample -cnotmatch 'SYNTHETIC_MARKER' -or
                $savedReview.findings[0].invariant -cne 'defect-b requires T3 >= T2' -or
                $savedSummary.unresolvedFindings[0].actual -cne 'Ready' -or
                $savedSummary.unresolvedFindings[0].expected -cne 'ClockRegression' -or
                (Get-Content -LiteralPath $outcome.reportPath -Raw) -cnotmatch 'SYNTHETIC_MARKER') {
                Stop-AgentLoop 'DryRunReviewReport'
            }
        }
        if ($outcome.verdict -ne $expectedVerdict -or $outcome.reason -ne $case.Reason -or
            ($trace -join ',') -ne $case.Trace -or ($replies.Count -gt 0 -and $case.Name -ne 'regression-failed') -or
            $outcome.published -ne [bool]$case.Publish -or
            ($newHead -ne $expectedSource) -ne [bool]$case.Publish -or
            ($case.Publish -and $state.checkedHead -cne $newHead) -or
            (Test-Path -LiteralPath "$repo/user.txt") -ne $expectedForeignEdit -or
            -not $state.eachCounterexampleDelivered -or
            ($outcome.rounds -gt 1 -and -not $state.checkedPreviousIds) -or
            ($logs -join '') -match 'synthetic-do-not-record' -or
            (($roundLogs | Get-Content -Raw) -join '') -match 'SYNTHETIC_MARKER' -or $roundLogs.Count -ne $expectedLogs) {
            Write-Host "DryRun $($case.Name): received $($outcome.verdict)/$($outcome.reason) [$($trace -join ',')]."
            Stop-AgentLoop 'DryRunAssertion'
        }
        Write-Host "DryRun $($case.Name): OK ($($outcome.verdict)/$($outcome.reason))"
        @{ scenario = $case.Name; verdict = $outcome.verdict; reason = $outcome.reason; calls = @($trace.ToArray()) }
    }
    $results += Test-DryRunLiveEvents $Directory
    @{ verdict = 'PASS'; scenarios = @($results) } | ConvertTo-Json -Depth 6 |
        Set-Content -LiteralPath (Join-Path $Directory 'summary.json')
}
