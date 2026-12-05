<#
.SYNOPSIS
Exports a stratified sample of rejected or nonsensical LLM decisions for the failure taxonomy.

.DESCRIPTION
Reads the JSONL produced by the experiment runner, keeps the decisions that failed, were rejected
or fell back to the rule policy, and writes a fixed-size sample whose rejection reasons are spread
evenly. The prompt and the raw response come from the decision record, so the sample can be coded
into the five taxonomy categories without replaying the sessions.

A record is eligible when it matches one of: failed, proposal rejected, executed action illegal or
fallback. Records carrying the API key are redacted before they are written.

.EXAMPLE
pwsh Tools/export-failure-samples.ps1

.EXAMPLE
pwsh Tools/export-failure-samples.ps1 -InputPath TestResults/experiment -Count 60

.EXAMPLE
pwsh Tools/export-failure-samples.ps1 -SelfTest
#>
[CmdletBinding()]
param(
    [string]$InputPath = 'TestResults/experiment',
    [string]$OutDirectory = 'TestResults/failure-samples',
    [int]$Count = 60,
    [switch]$SelfTest
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot

function Get-SecretValues {
    $values = @()
    $key = [Environment]::GetEnvironmentVariable('DEEPSEEK_API_KEY')
    if (-not [string]::IsNullOrWhiteSpace($key)) { $values += $key }
    return $values
}

function Protect-Secret {
    param([string]$Text, [string[]]$Secrets)

    if ([string]::IsNullOrEmpty($Text)) { return $Text }
    $result = $Text
    foreach ($secret in $Secrets) {
        if (-not [string]::IsNullOrWhiteSpace($secret)) {
            $result = $result.Replace($secret, '<redacted>')
        }
    }
    return ($result -replace '(?i)Bearer\s+[A-Za-z0-9._\-]+', 'Bearer <redacted>')
}

function Test-EligibleDecision {
    param($Record)

    if ($Record.type -ne 'decision') { return $false }
    return [bool](
        $Record.failed -eq $true -or
        $Record.proposal_legal -eq $false -or
        $Record.executed_legal -eq $false -or
        $Record.fallback -eq $true
    )
}

function Get-DecisionRecords {
    param([string]$Path)

    $files = if (Test-Path -LiteralPath $Path -PathType Leaf) {
        @(Get-Item -LiteralPath $Path)
    } else {
        @(Get-ChildItem -LiteralPath $Path -Recurse -Filter *.jsonl -File)
    }

    $records = foreach ($file in $files) {
        foreach ($line in Get-Content -LiteralPath $file.FullName) {
            if ([string]::IsNullOrWhiteSpace($line)) { continue }
            try { $record = $line | ConvertFrom-Json } catch { continue }
            if (Test-EligibleDecision $record) {
                [pscustomobject]@{
                    session = $record.session
                    arm = $record.arm
                    game_time = $record.game_time
                    state = $record.state
                    rejection = if ($record.rejection) { $record.rejection } else { 'none' }
                    proposed = $record.proposed
                    proposal_legal = $record.proposal_legal
                    executed = $record.executed
                    executed_legal = $record.executed_legal
                    fallback = $record.fallback
                    failed = $record.failed
                    deadline_miss = $record.deadline_miss
                    latency_ms = $record.latency_ms
                    prompt_hash = $record.prompt_hash
                    prompt = $record.prompt
                    raw_response = $record.raw_response
                }
            }
        }
    }

    return @($records | Sort-Object session, game_time)
}

function Select-Stratified {
    param([object[]]$Records, [int]$Count)

    if ($Count -le 0 -or $Records.Count -eq 0) { return @() }

    $groups = @($Records | Group-Object -Property rejection | Sort-Object Name)
    $selected = [System.Collections.Generic.List[object]]::new()
    $index = 0

    while ($selected.Count -lt $Count) {
        $added = $false
        foreach ($group in $groups) {
            if ($selected.Count -ge $Count) { break }
            if ($index -lt $group.Count) {
                $selected.Add($group.Group[$index])
                $added = $true
            }
        }
        if (-not $added) { break }
        $index++
    }

    return @($selected)
}

function Invoke-SelfTest {
    $temp = Join-Path ([System.IO.Path]::GetTempPath()) "failure-samples-$([guid]::NewGuid().ToString('N'))"
    New-Item -ItemType Directory -Force -Path $temp | Out-Null
    try {
        $lines = @(
            '{"type":"decision","session":"C-expert-1","arm":"C","game_time":10,"rejection":"unknownaction","proposal_legal":false,"executed":"SpawnHealthPack","executed_legal":true,"fallback":true,"failed":false}',
            '{"type":"decision","session":"C-expert-1","arm":"C","game_time":11,"rejection":"noteligible","proposal_legal":false,"failed":false}',
            '{"type":"decision","session":"B-novice-1","arm":"B","game_time":12,"rejection":null,"proposal_legal":true,"executed":"SpawnHorde","executed_legal":true,"fallback":false,"failed":false}',
            '{"type":"decision","session":"B-novice-1","arm":"B","game_time":13,"rejection":null,"proposal_legal":false,"failed":true}',
            '{"type":"decision","session":"B-novice-2","arm":"B","game_time":14,"rejection":"unknownaction","proposal_legal":false,"failed":false}',
            '{"type":"window","session":"B-novice-2"}'
        )
        $path = Join-Path $temp 'sample.jsonl'
        Set-Content -LiteralPath $path -Value $lines -Encoding utf8

        $records = Get-DecisionRecords -Path $path
        if ($records.Count -ne 4) { throw "expected 4 eligible records, got $($records.Count)" }
        if (@($records | Where-Object { $_.session -eq 'B-novice-1' -and $_.game_time -eq 12 }).Count -ne 0) {
            throw 'a legal decision was selected'
        }

        $selected = Select-Stratified -Records $records -Count 3
        if ($selected.Count -ne 3) { throw "expected 3 samples, got $($selected.Count)" }
        $reasons = @($selected | ForEach-Object { $_.rejection } | Sort-Object -Unique)
        if ($reasons.Count -ne 3) { throw "expected 3 distinct reasons, got $($reasons -join ',')" }

        $redacted = Protect-Secret -Text 'Authorization: Bearer abc.def-123' -Secrets @()
        if ($redacted -notmatch '<redacted>') { throw 'bearer token was not redacted' }

        $capped = Select-Stratified -Records $records -Count 100
        if ($capped.Count -ne 4) { throw "expected the selection to cap at the record count, got $($capped.Count)" }

        Write-Host 'Self-test passed.'
    } finally {
        Remove-Item -LiteralPath $temp -Recurse -Force -ErrorAction SilentlyContinue
    }
}

if ($SelfTest) {
    Invoke-SelfTest
    exit 0
}

$inputFull = if ([System.IO.Path]::IsPathRooted($InputPath)) { $InputPath } else { Join-Path $root $InputPath }
if (-not (Test-Path -LiteralPath $inputFull)) { throw "Input path not found: $inputFull" }

$secrets = Get-SecretValues
$records = Get-DecisionRecords -Path $inputFull
if ($records.Count -eq 0) { throw "No eligible decisions under $inputFull. Run arms B/C first." }

$selected = Select-Stratified -Records $records -Count $Count
$outFull = if ([System.IO.Path]::IsPathRooted($OutDirectory)) { $OutDirectory } else { Join-Path $root $OutDirectory }
New-Item -ItemType Directory -Force -Path $outFull | Out-Null

$rows = foreach ($record in $selected) {
    [pscustomobject]@{
        session = $record.session
        arm = $record.arm
        game_time = $record.game_time
        state = $record.state
        rejection = $record.rejection
        proposed = $record.proposed
        proposal_legal = $record.proposal_legal
        executed = $record.executed
        executed_legal = $record.executed_legal
        fallback = $record.fallback
        failed = $record.failed
        deadline_miss = $record.deadline_miss
        latency_ms = $record.latency_ms
        prompt_hash = $record.prompt_hash
        prompt = Protect-Secret -Text $record.prompt -Secrets $secrets
        raw_response = Protect-Secret -Text $record.raw_response -Secrets $secrets
    }
}

$csvPath = Join-Path $outFull 'failure-samples.csv'
$mdPath = Join-Path $outFull 'failure-samples.md'
$rows | Export-Csv -LiteralPath $csvPath -NoTypeInformation -Encoding utf8

$byReason = $rows | Group-Object -Property rejection | Sort-Object Name
$markdown = [System.Collections.Generic.List[string]]::new()
$markdown.Add('# Failure samples')
$markdown.Add('')
$markdown.Add("Eligible decisions: $($records.Count); exported: $($rows.Count); requested: $Count.")
$markdown.Add('')
$markdown.Add('| Rejection | Samples |')
$markdown.Add('| --- | --- |')
foreach ($group in $byReason) { $markdown.Add("| $($group.Name) | $($group.Count) |") }
$markdown.Add('')
$markdown.Add('| Session | t | State | Rejection | Proposed | Executed | Failed | Deadline | Prompt hash |')
$markdown.Add('| --- | --- | --- | --- | --- | --- | --- | --- | --- |')
foreach ($row in $rows) {
    $markdown.Add("| $($row.session) | $($row.game_time) | $($row.state) | $($row.rejection) | $($row.proposed) | $($row.executed) | $($row.failed) | $($row.deadline_miss) | $($row.prompt_hash) |")
}
$markdown.Add('')
$markdown.Add('Full prompts and raw responses are in `failure-samples.csv`.')
Set-Content -LiteralPath $mdPath -Value $markdown -Encoding utf8

Write-Host "Exported $($rows.Count) of $($records.Count) eligible decisions."
Write-Host "CSV: $csvPath"
Write-Host "Markdown: $mdPath"
