param(
    [string]$PipeName = "mcloud-client",
    [Parameter(Mandatory = $true)][string]$OutputPath,
    [int]$IntervalSeconds = 60,
    [int]$DurationDays = 7
)

$ErrorActionPreference = "Stop"
if ($IntervalSeconds -lt 1 -or $DurationDays -lt 1) { throw "IntervalSeconds and DurationDays must be positive" }
$deadline = [DateTimeOffset]::UtcNow.AddDays($DurationDays)
$directory = Split-Path -Parent $OutputPath
if ($directory) { New-Item -ItemType Directory -Path $directory -Force | Out-Null }

function Send-Metrics {
    param($Stream)
    $message = '{"type":"request","v":1,"id":1,"method":"metrics","params":{}}'
    $bytes = [Text.Encoding]::UTF8.GetBytes($message)
    $prefix = [byte[]]@((($bytes.Length -shr 24) -band 255), (($bytes.Length -shr 16) -band 255), (($bytes.Length -shr 8) -band 255), ($bytes.Length -band 255))
    $Stream.Write($prefix, 0, 4)
    $Stream.Write($bytes, 0, $bytes.Length)
    $Stream.Flush()
    while ($true) {
        $header = New-Object byte[] 4
        $read = 0
        while ($read -lt 4) {
            $n = $Stream.Read($header, $read, 4 - $read)
            if ($n -eq 0) { throw "IPC closed while reading frame header" }
            $read += $n
        }
        $length = ([int]$header[0] -shl 24) -bor ([int]$header[1] -shl 16) -bor ([int]$header[2] -shl 8) -bor [int]$header[3]
        if ($length -le 0 -or $length -gt 1MB) { throw "Invalid IPC frame length" }
        $body = New-Object byte[] $length
        $offset = 0
        while ($offset -lt $length) {
            $n = $Stream.Read($body, $offset, $length - $offset)
            if ($n -eq 0) { throw "IPC closed while reading frame body" }
            $offset += $n
        }
        $frame = [Text.Encoding]::UTF8.GetString($body) | ConvertFrom-Json
        if ($frame.type -eq "response" -and $frame.id -eq 1) {
            if (!$frame.ok) { throw "metrics failed: $($frame.error.message)" }
            return $frame.result
        }
    }
}

while ([DateTimeOffset]::UtcNow -lt $deadline) {
    $stream = [System.IO.Pipes.NamedPipeClientStream]::new(".", $PipeName, [System.IO.Pipes.PipeDirection]::InOut)
    try {
        $stream.Connect(5000)
        while ([DateTimeOffset]::UtcNow -lt $deadline) {
            $metrics = Send-Metrics $stream
            $entry = [ordered]@{
                timestamp = [DateTimeOffset]::UtcNow.ToString("O")
                connection_metrics = $metrics.connection_metrics
            }
            Add-Content -Path $OutputPath -Value ($entry | ConvertTo-Json -Depth 12 -Compress) -Encoding utf8
            Start-Sleep -Seconds $IntervalSeconds
        }
    }
    catch {
        Write-Warning "metrics collection interrupted: $($_.Exception.Message)"
        Start-Sleep -Seconds 5
    }
    finally {
        $stream.Dispose()
    }
}
