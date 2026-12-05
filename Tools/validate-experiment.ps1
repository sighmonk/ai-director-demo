<#
.SYNOPSIS
Validates experiment JSONL against Experiments/experiment.schema.json.

.DESCRIPTION
Checks a single session file or every file under a run directory: each line parses, the first record
is session_start, session_summary is the only last record, every record type and field matches the
schema, schema_version agrees with the schema file, and the arm/bot/seed match the directory layout
<run>/<arm>/<bot>/<seed>.jsonl.

Values are judged by their JSON kind with System.Text.Json, so an ISO timestamp stays a string and is
not silently converted to a DateTime by PowerShell.

Exit codes: 0 all valid, 1 validation failed, 2 usage error.

.EXAMPLE
pwsh Tools/validate-experiment.ps1 -Path TestResults/experiment/C/novice/1.jsonl

.EXAMPLE
pwsh Tools/validate-experiment.ps1 -Path TestResults/experiment -Quiet

.EXAMPLE
pwsh Tools/validate-experiment.ps1 -SelfTest
#>
[CmdletBinding()]
param(
    [string]$Path,
    [string]$SchemaPath = 'Experiments/experiment.schema.json',
    [switch]$Quiet,
    [switch]$SelfTest
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$StringKind = [System.Text.Json.JsonValueKind]::String
$NumberKind = [System.Text.Json.JsonValueKind]::Number
$ObjectKind = [System.Text.Json.JsonValueKind]::Object
$ArrayKind = [System.Text.Json.JsonValueKind]::Array
$TrueKind = [System.Text.Json.JsonValueKind]::True
$FalseKind = [System.Text.Json.JsonValueKind]::False
$NullKind = [System.Text.Json.JsonValueKind]::Null

function Test-JsonType {
    param([System.Text.Json.JsonElement]$Value, [string]$Type)

    if ($Type.EndsWith('|null')) {
        if ($Value.ValueKind -eq $NullKind) { return $true }
        return Test-JsonType -Value $Value -Type $Type.Substring(0, $Type.Length - 5)
    }

    switch ($Type) {
        'string' { return $Value.ValueKind -eq $StringKind }
        'boolean' { return ($Value.ValueKind -eq $TrueKind) -or ($Value.ValueKind -eq $FalseKind) }
        'number' { return $Value.ValueKind -eq $NumberKind }
        'integer' {
            if ($Value.ValueKind -ne $NumberKind) { return $false }
            $asLong = [long]0
            if ($Value.TryGetInt64([ref]$asLong)) { return $true }
            $asDouble = [double]0
            if ($Value.TryGetDouble([ref]$asDouble)) { return $asDouble -eq [math]::Truncate($asDouble) }
            return $false
        }
        'object' { return $Value.ValueKind -eq $ObjectKind }
        'array' { return $Value.ValueKind -eq $ArrayKind }
        default { throw "Unknown schema type '$Type'." }
    }
}

function Get-JsonString {
    param([System.Text.Json.JsonElement]$Element, [string]$Name)

    $value = [System.Text.Json.JsonElement]::new()
    if (-not $Element.TryGetProperty($Name, [ref]$value)) { return $null }
    if ($value.ValueKind -ne $StringKind) { return $null }
    return $value.GetString()
}

function Test-SessionFile {
    param([string]$File, $Schema)

    $errors = [System.Collections.Generic.List[string]]::new()
    $lines = @(Get-Content -LiteralPath $File)
    if ($lines.Count -eq 0) {
        $errors.Add("${File}:1: empty file")
        return $errors
    }

    $documents = [System.Collections.Generic.List[object]]::new()
    $records = [System.Collections.Generic.List[object]]::new()
    try {
        for ($i = 0; $i -lt $lines.Count; $i++) {
            if ([string]::IsNullOrWhiteSpace($lines[$i])) {
                $errors.Add("${File}:$($i + 1): empty line")
                continue
            }
            try {
                $document = [System.Text.Json.JsonDocument]::Parse($lines[$i])
                $documents.Add($document)
                $records.Add([pscustomobject]@{ Line = $i + 1; Root = $document.RootElement })
            } catch {
                $errors.Add("${File}:$($i + 1): invalid JSON")
            }
        }

        if ($errors.Count -gt 0) { return $errors }

        $first = $records[0].Root
        $last = $records[-1].Root
        if ((Get-JsonString -Element $first -Name 'type') -ne 'session_start') {
            $errors.Add("${File}:1: first record must be session_start")
        }
        if ((Get-JsonString -Element $last -Name 'type') -ne 'session_summary') {
            $errors.Add("${File}:$($records[-1].Line): last record must be session_summary")
        }

        $starts = 0
        $summaries = 0
        foreach ($entry in $records) {
            $record = $entry.Root
            $type = Get-JsonString -Element $record -Name 'type'
            if ([string]::IsNullOrWhiteSpace($type)) {
                $errors.Add("${File}:$($entry.Line): missing type")
                continue
            }

            $definition = $Schema.records.PSObject.Properties[$type]
            if ($null -eq $definition) {
                $errors.Add("${File}:$($entry.Line): unknown record type '$type'")
                continue
            }

            if ($type -eq 'session_start') { $starts++ }
            if ($type -eq 'session_summary') {
                $summaries++
                if ($entry.Line -ne $records[-1].Line) {
                    $errors.Add("${File}:$($entry.Line): session_summary must be the last record")
                }
            }

            foreach ($field in $definition.Value.PSObject.Properties) {
                $value = [System.Text.Json.JsonElement]::new()
                if (-not $record.TryGetProperty($field.Name, [ref]$value)) {
                    $errors.Add("${File}:$($entry.Line): $type missing field '$($field.Name)'")
                    continue
                }
                if (-not (Test-JsonType -Value $value -Type $field.Value)) {
                    $errors.Add("${File}:$($entry.Line): $type field '$($field.Name)' expected $($field.Value)")
                }
            }

            if ($type -eq 'session_start' -or $type -eq 'session_summary') {
                $version = [System.Text.Json.JsonElement]::new()
                if (-not $record.TryGetProperty('schema_version', [ref]$version) -or
                    $version.ValueKind -ne $NumberKind -or
                    $version.GetInt32() -ne [int]$Schema.schema_version) {
                    $errors.Add("${File}:$($entry.Line): schema_version does not match $($Schema.schema_version)")
                }
            }
        }

        if ($starts -ne 1) { $errors.Add("${File}: expected exactly one session_start, found $starts") }
        if ($summaries -ne 1) { $errors.Add("${File}: expected exactly one session_summary, found $summaries") }

        if ((Get-JsonString -Element $first -Name 'type') -eq 'session_start') {
            # <run>/<arm>/<bot>/<seed>.jsonl — only checked when the path follows the layout.
            $bot = Split-Path -Leaf (Split-Path -Parent $File)
            $arm = Split-Path -Leaf (Split-Path -Parent (Split-Path -Parent $File))
            $seedText = [System.IO.Path]::GetFileNameWithoutExtension($File)
            if ($arm -match '^[SABC]$' -and $seedText -match '^\d+$') {
                if ($arm -ne (Get-JsonString -Element $first -Name 'arm')) {
                    $errors.Add("${File}: session_start arm does not match path '$arm'")
                }
                if ($bot -ne (Get-JsonString -Element $first -Name 'bot')) {
                    $errors.Add("${File}: session_start bot does not match path '$bot'")
                }
                $seed = [System.Text.Json.JsonElement]::new()
                if (-not $first.TryGetProperty('seed', [ref]$seed) -or $seed.ValueKind -ne $NumberKind -or
                    $seed.GetInt32() -ne [int]$seedText) {
                    $errors.Add("${File}: session_start seed does not match path '$seedText'")
                }
            }
        }

        return $errors
    } finally {
        foreach ($document in $documents) { $document.Dispose() }
    }
}

function New-FixtureValue {
    param([string]$Type)

    switch ($Type) {
        'string' { return 'x' }
        'integer' { return 1 }
        'number' { return 1.5 }
        'boolean' { return $true }
        'object' { return @{} }
        'array' { return @() }
        default {
            if ($Type.EndsWith('|null')) { return $null }
            throw "Unknown schema type '$Type'."
        }
    }
}

function New-FixtureRecord {
    param([string]$RecordType, $Schema)

    $ordered = [ordered]@{ type = $RecordType }
    foreach ($field in $Schema.records.$RecordType.PSObject.Properties) {
        $ordered[$field.Name] = New-FixtureValue -Type $field.Value
    }
    return [pscustomobject]$ordered
}

function Invoke-SelfTest {
    $schemaFile = Join-Path $root 'Experiments/experiment.schema.json'
    $schema = Get-Content -LiteralPath $schemaFile -Raw | ConvertFrom-Json
    $temp = Join-Path ([System.IO.Path]::GetTempPath()) "validate-experiment-$([guid]::NewGuid().ToString('N'))"
    $sessionDir = Join-Path $temp 'C/novice'
    New-Item -ItemType Directory -Force -Path $sessionDir | Out-Null
    $validPath = Join-Path $sessionDir '1.jsonl'

    try {
        $start = New-FixtureRecord -RecordType 'session_start' -Schema $schema
        $start.session = 'C-novice-1'
        $start.arm = 'C'
        $start.bot = 'novice'
        $start.seed = 1
        $window = New-FixtureRecord -RecordType 'window' -Schema $schema
        $window.session = 'C-novice-1'
        $window.arm = 'C'
        $window.bot = 'novice'
        $window.seed = 1
        $summary = New-FixtureRecord -RecordType 'session_summary' -Schema $schema
        $summary.session = 'C-novice-1'
        $summary.arm = 'C'
        $summary.bot = 'novice'
        $summary.seed = 1

        $validLines = @($start, $window, $summary) | ForEach-Object { $_ | ConvertTo-Json -Compress -Depth 6 }
        Set-Content -LiteralPath $validPath -Value $validLines -Encoding utf8
        if ((Test-SessionFile -File $validPath -Schema $schema).Count -ne 0) {
            throw 'a valid fixture was rejected'
        }

        $cases = [ordered]@{
            truncated = $validLines[0..1]
            reordered = @($validLines[0], $validLines[2], $validLines[1])
            mistyped = @($validLines[0], ($validLines[1] -replace '"seed":1', '"seed":"one"'), $validLines[2])
            unknown = @($validLines[0], '{"type":"mystery"}', $validLines[2])
            nosummary = @($validLines[0])
            wrongseed = @(($validLines[0] -replace '"seed":1', '"seed":2'), $validLines[1], $validLines[2])
        }
        foreach ($name in $cases.Keys) {
            Set-Content -LiteralPath $validPath -Value $cases[$name] -Encoding utf8
            if ((Test-SessionFile -File $validPath -Schema $schema).Count -eq 0) {
                throw "a $name fixture was accepted"
            }
        }

        Write-Host 'Self-test passed.'
    } finally {
        Remove-Item -LiteralPath $temp -Recurse -Force -ErrorAction SilentlyContinue
    }
}

if ($SelfTest) {
    Invoke-SelfTest
    exit 0
}

if ([string]::IsNullOrWhiteSpace($Path)) {
    Write-Error ' -Path is required unless -SelfTest is passed.'
    exit 2
}

$schemaFull = if ([System.IO.Path]::IsPathRooted($SchemaPath)) { $SchemaPath } else { Join-Path $root $SchemaPath }
if (-not (Test-Path -LiteralPath $schemaFull)) {
    Write-Error "Schema not found: $schemaFull"
    exit 2
}
$schema = Get-Content -LiteralPath $schemaFull -Raw | ConvertFrom-Json

$pathFull = if ([System.IO.Path]::IsPathRooted($Path)) { $Path } else { Join-Path $root $Path }
if (-not (Test-Path -LiteralPath $pathFull)) {
    Write-Error "Path not found: $pathFull"
    exit 2
}

$files = if (Test-Path -LiteralPath $pathFull -PathType Leaf) {
    @(Get-Item -LiteralPath $pathFull)
} else {
    @(Get-ChildItem -LiteralPath $pathFull -Recurse -Filter *.jsonl -File)
}
if ($files.Count -eq 0) {
    Write-Error "No JSONL files under $pathFull"
    exit 2
}

$failures = 0
foreach ($file in $files) {
    $errors = Test-SessionFile -File $file.FullName -Schema $schema
    if ($errors.Count -gt 0) {
        $failures++
        foreach ($message in $errors) { Write-Host $message }
    }
}

if ($failures -gt 0) {
    Write-Host "Invalid sessions: $failures/$($files.Count)."
    exit 1
}

if (-not $Quiet) { Write-Host "Valid sessions: $($files.Count)/$($files.Count)." }
exit 0
