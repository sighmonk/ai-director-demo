<#
.SYNOPSIS
Runs the four-arm master's thesis experiment matrix headless and writes JSONL per session.

.DESCRIPTION
The tracked config (Experiments/experiment.json) defines the arms, bots, seeds, session length,
perturbation and the pinned LLM settings. Every session runs in its own headless Godot process with
a fixed 1/60 process step, so autoload state never leaks between seeds.

Resume is session granularity: a JSONL file that already ends with a session_summary record is
skipped, and a partial file is deleted and replayed. Use -Force to replay everything.

.EXAMPLE
pwsh Tools/experiment.ps1 -Pilot

.EXAMPLE
pwsh Tools/experiment.ps1 -Parallel 4

.EXAMPLE
pwsh Tools/experiment.ps1 -Arms A,B -Bots expert -Seeds 1,2 -SessionSeconds 120 -Parallel 2
#>
[CmdletBinding()]
param(
    [string]$GodotBin = 'C:\Godot\4.7.2mono\Godot_v4.7.2-stable_mono_win64_console.exe',
    [string]$ConfigPath = 'Experiments/experiment.json',
    [string]$OutDirectory = 'TestResults/experiment',
    [string[]]$Arms,
    [string[]]$Bots,
    [string[]]$Seeds,
    [int]$SessionSeconds = 0,
    [int]$Parallel = 1,
    [int]$TimeoutMinutes = 45,
    [string]$SchemaPath = 'Experiments/experiment.schema.json',
    [switch]$SkipValidation,
    [switch]$Pilot,
    [switch]$Force,
    [switch]$List
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$configFull = if ([System.IO.Path]::IsPathRooted($ConfigPath)) { $ConfigPath } else { Join-Path $root $ConfigPath }
$schemaFull = if ([System.IO.Path]::IsPathRooted($SchemaPath)) { $SchemaPath } else { Join-Path $root $SchemaPath }
$validatorScript = Join-Path $PSScriptRoot 'validate-experiment.ps1'
if (-not (Test-Path -LiteralPath $configFull)) { throw "Experiment config not found: $configFull" }
if (-not $SkipValidation -and -not (Test-Path -LiteralPath $validatorScript)) { throw "Validator not found: $validatorScript" }

$config = Get-Content -LiteralPath $configFull -Raw | ConvertFrom-Json
$validArms = @('S', 'A', 'B', 'C')
$configArms = @($config.arms | ForEach-Object { ([string]$_).Trim().ToUpperInvariant() })
$configBots = @($config.bots | ForEach-Object { ([string]$_).Trim().ToLowerInvariant() })
$configSeeds = @($config.seeds | ForEach-Object { [int]$_ })
$stepHz = [int]$config.stepHz
$configuredSeconds = [int]$config.sessionSeconds

if ($configArms.Count -eq 0) { throw 'The config lists no arms.' }
if ($configBots.Count -eq 0) { throw 'The config lists no bots.' }
if ($configSeeds.Count -eq 0) { throw 'The config lists no seeds.' }
if ($stepHz -le 0) { throw 'The config stepHz must be positive.' }

$selectedArms = if ($Arms) { @($Arms | ForEach-Object { $_ -split ',' }) } else { $configArms }
$selectedArms = @($selectedArms | ForEach-Object { $_.Trim().ToUpperInvariant() } | Where-Object { $_ } | Select-Object -Unique)
foreach ($arm in $selectedArms) {
    if ($validArms -notcontains $arm) { throw "Unknown arm '$arm'. Use S, A, B or C." }
    if ($configArms -notcontains $arm) { throw "Arm '$arm' is not listed in the config." }
}

$selectedBots = if ($Bots) { @($Bots | ForEach-Object { $_ -split ',' }) } else { $configBots }
$selectedBots = @($selectedBots | ForEach-Object { $_.Trim().ToLowerInvariant() } | Where-Object { $_ } | Select-Object -Unique)
foreach ($bot in $selectedBots) {
    if ($configBots -notcontains $bot) { throw "Bot '$bot' is not listed in the config." }
}

if ($Pilot) {
    $selectedSeeds = @($configSeeds | Select-Object -First 1)
} elseif ($Seeds) {
    $parsedSeeds = @()
    foreach ($value in ($Seeds | ForEach-Object { $_ -split ',' })) {
        if ([string]::IsNullOrWhiteSpace($value)) { continue }
        [int]$parsed = 0
        if (-not [int]::TryParse($value.Trim(), [ref]$parsed)) { throw "Seed '$value' is not an integer." }
        $parsedSeeds += $parsed
    }
    $selectedSeeds = @($parsedSeeds | Select-Object -Unique)
} else {
    $selectedSeeds = $configSeeds
}

foreach ($seed in $selectedSeeds) {
    if ($seed -le 0) { throw "Seed $seed must be positive." }
    if ($configSeeds -notcontains $seed) { throw "Seed $seed is not listed in the config." }
}

$seconds = if ($SessionSeconds -gt 0) { $SessionSeconds } else { $configuredSeconds }
if ($seconds -le 0) { throw 'SessionSeconds must be positive.' }
if ($Parallel -lt 1) { throw 'Parallel must be at least 1.' }

# Tokens stay local: read only the DeepSeek variables from .env when the process has no value.
$envFile = Join-Path $root '.env'
if (Test-Path -LiteralPath $envFile) {
    foreach ($line in Get-Content -LiteralPath $envFile) {
        if ($line -match '^\s*([A-Za-z_][A-Za-z0-9_]*)=(.*)$') {
            $name = $matches[1]
            $value = $matches[2].Trim()
            if ($name -like 'DEEPSEEK_*' -and [string]::IsNullOrWhiteSpace([Environment]::GetEnvironmentVariable($name, 'Process'))) {
                [Environment]::SetEnvironmentVariable($name, $value, 'Process')
            }
        }
    }
}

if ($selectedArms | Where-Object { $_ -in @('B', 'C') }) {
    if ([string]::IsNullOrWhiteSpace($env:DEEPSEEK_API_KEY)) {
        throw 'DEEPSEEK_API_KEY is not set. Arms B and C need the provider key; put it in .env or the environment.'
    }
}

$outputDirectory = if ([System.IO.Path]::IsPathRooted($OutDirectory)) { $OutDirectory } else { Join-Path $root $OutDirectory }
$logDirectory = Join-Path $outputDirectory 'logs'

$sessions = foreach ($bot in $selectedBots) {
    foreach ($seed in $selectedSeeds) {
        foreach ($arm in $selectedArms) {
            [pscustomobject]@{ Arm = $arm; Bot = $bot; Seed = $seed }
        }
    }
}

if ($List) {
    $sessions | Format-Table -AutoSize
    Write-Host "$($sessions.Count) session(s), $seconds s each."
    return
}

New-Item -ItemType Directory -Force -Path $outputDirectory | Out-Null
New-Item -ItemType Directory -Force -Path $logDirectory | Out-Null

function Test-SessionComplete {
    param([string]$Path)
    if (-not (Test-Path -LiteralPath $Path)) { return $false }
    $last = Get-Content -LiteralPath $Path -Tail 1 -ErrorAction SilentlyContinue
    return ($last -match '"type":"session_summary"')
}

function Wait-SessionBatch {
    param([object[]]$Batch)
    try {
        foreach ($job in $Batch) {
            if (-not $job.Process.WaitForExit($TimeoutMinutes * 60 * 1000)) {
                Stop-Process -Id $job.Process.Id -Force -ErrorAction SilentlyContinue
                throw "[$($job.Arm)/$($job.Bot)] seed $($job.Seed) exceeded $TimeoutMinutes minutes."
            }
            if (-not (Test-SessionComplete -Path $job.Record)) {
                throw "[$($job.Arm)/$($job.Bot)] seed $($job.Seed) exited with $($job.Process.ExitCode) and wrote no complete record. See $($job.Log)."
            }
            if (-not $SkipValidation) {
                $validation = & pwsh -NoProfile -File $validatorScript -Path $job.Record -SchemaPath $schemaFull -Quiet 2>&1
                if ($LASTEXITCODE -ne 0) {
                    $detail = (@($validation) | Select-Object -First 3) -join ' | '
                    throw "[$($job.Arm)/$($job.Bot)] seed $($job.Seed) failed schema validation: $detail"
                }
            }
            if ($job.Process.ExitCode -ne 0) {
                Write-Warning "[$($job.Arm)/$($job.Bot)] seed $($job.Seed) exited with $($job.Process.ExitCode) after writing its record (Godot shutdown)."
            }
        }
    }
    catch {
        foreach ($job in $Batch) {
            if (-not $job.Process.HasExited) {
                Stop-Process -Id $job.Process.Id -Force -ErrorAction SilentlyContinue
            }
        }
        throw
    }
}

Write-Host 'Importing the Godot project...'
& $GodotBin --headless --path $root --import *> $null
if ($LASTEXITCODE -ne 0) { throw "Godot import failed with exit code $LASTEXITCODE." }

$batch = @()
$skipped = 0
foreach ($session in $sessions) {
    $recordDirectory = Join-Path $outputDirectory (Join-Path $session.Arm $session.Bot)
    New-Item -ItemType Directory -Force -Path $recordDirectory | Out-Null
    $recordPath = Join-Path $recordDirectory "$($session.Seed).jsonl"

    if ((Test-SessionComplete -Path $recordPath) -and -not $Force) {
        if (-not $SkipValidation) {
            & pwsh -NoProfile -File $validatorScript -Path $recordPath -SchemaPath $schemaFull -Quiet
            if ($LASTEXITCODE -ne 0) { throw "Schema validation failed for completed session $recordPath." }
        }
        Write-Host "[$($session.Arm)/$($session.Bot)] seed $($session.Seed) already complete, skipped."
        $skipped++
        continue
    }

    if (Test-Path -LiteralPath $recordPath) { Remove-Item -LiteralPath $recordPath -Force }

    Write-Host "[$($session.Arm)/$($session.Bot)] seed $($session.Seed)..."
    $logPath = Join-Path $logDirectory "$($session.Arm)-$($session.Bot)-$($session.Seed).log"
    $errorPath = Join-Path $logDirectory "$($session.Arm)-$($session.Bot)-$($session.Seed).err.log"
    $arguments = @(
        '--headless',
        '--path', $root,
        '--fixed-fps', "$stepHz",
        '--',
        "--experiment-config=$configFull",
        "--experiment-arm=$($session.Arm)",
        "--experiment-bot=$($session.Bot)",
        "--experiment-seed=$($session.Seed)",
        "--experiment-out=$recordPath"
    )
    if ($seconds -ne $configuredSeconds) { $arguments += "--experiment-seconds=$seconds" }
    $arguments = @($arguments | ForEach-Object { if ($_ -match '\s') { '"{0}"' -f $_ } else { $_ } })

    $process = Start-Process -FilePath $GodotBin -ArgumentList $arguments -NoNewWindow -PassThru `
        -RedirectStandardOutput $logPath -RedirectStandardError $errorPath
    $batch += [pscustomobject]@{
        Process = $process
        Arm = $session.Arm
        Bot = $session.Bot
        Seed = $session.Seed
        Record = $recordPath
        Log = $logPath
    }

    if ($batch.Count -lt $Parallel) { continue }

    Wait-SessionBatch -Batch $batch
    $batch = @()
}

if ($batch.Count -gt 0) {
    Wait-SessionBatch -Batch $batch
}

$complete = @($sessions | Where-Object {
    Test-SessionComplete -Path (Join-Path $outputDirectory (Join-Path $_.Arm $_.Bot) "$($_.Seed).jsonl")
})
Write-Host "Experiment sessions complete: $($complete.Count)/$($sessions.Count) (skipped before run: $skipped)."
Write-Host "Raw JSONL: $outputDirectory"
Write-Host "Logs: $logDirectory"
