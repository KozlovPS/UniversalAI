# Windows x64, CPU. Weights and binaries stay outside Git.
[CmdletBinding()]
param(
    [string]$Destination = (Join-Path $PSScriptRoot '../.local/day26-runtime'),
    [ValidateSet('4B','9B','9B-Q8')][string[]]$Qwen = @('4B','9B')
)
$ErrorActionPreference = 'Stop'
$runtimePath = [IO.Directory]::CreateDirectory($Destination).FullName

function Get-VerifiedFile($Name, $Uri, [long]$Length, $Sha256) {
    $target = Join-Path $runtimePath $Name
    if ((Test-Path -LiteralPath $target) -and (Get-FileHash -LiteralPath $target).Hash -eq $Sha256) { return $target }
    $partial = "$target.part"
    [long]$chunkSize = if ($Length -gt 1GB) { 8MB } else { 1MB }
    $parallel = if ($Length -gt 1GB) { 12 } else { 6 }
    $file = [IO.File]::Open($partial, [IO.FileMode]::OpenOrCreate, [IO.FileAccess]::Write, [IO.FileShare]::Read)
    try {
        if ($file.Length -gt $Length) { $file.SetLength(0) }
        if ($file.Length -lt $Length) { $file.SetLength($file.Length - ($file.Length % $chunkSize)) }
        $file.Position = $file.Length
        for ($batch = $file.Position; $batch -lt $Length; $batch += $parallel * $chunkSize) {
            $arguments = @('--parallel', '--parallel-max', "$parallel")
            $parts = @()
            try {
                for ($offset = $batch; $offset -lt [Math]::Min($batch + $parallel * $chunkSize, $Length); $offset += $chunkSize) {
                    $end = [Math]::Min($offset + $chunkSize - 1, $Length - 1)
                    if ($parts.Count) { $arguments += '--next' }
                    $part = "$partial.$offset"
                    $parts += $part
                    $arguments += @('-fsSL', '--retry', '3', '--connect-timeout', '15', '--max-time', '180', '--range', "$offset-$end", '-o', $part, $Uri)
                }
                & curl.exe @arguments
                if ($LASTEXITCODE) { throw "Download failed: $Name" }
                foreach ($part in $parts) {
                    $chunk = [IO.File]::OpenRead($part)
                    try {
                        if ($chunk.Length -ne [Math]::Min($chunkSize, $Length - $file.Position)) { throw "Incomplete download: $Name" }
                        $chunk.CopyTo($file)
                    } finally { $chunk.Dispose() }
                }
                if ($Length -gt 1GB) { Write-Host ("{0}: {1:P0}" -f $Name, ($file.Position / $Length)) }
            } finally {
                foreach ($part in $parts) {
                    if (Test-Path -LiteralPath $part) { Remove-Item -LiteralPath $part }
                }
            }
        }
    } finally { $file.Dispose() }
    if ((Get-FileHash -LiteralPath $partial).Hash -ne $Sha256) {
        Remove-Item -LiteralPath $partial
        throw "SHA-256 mismatch: $Name"
    }
    Move-Item -Force -LiteralPath $partial -Destination $target
    return $target
}

$archive = Get-VerifiedFile 'llama-b13171-bin-win-cpu-x64.zip' 'https://github.com/ggml-org/llama.cpp/releases/download/b13171/llama-b13171-bin-win-cpu-x64.zip' 25741203 '5d91f747a77f5418ba825ec7f6b7a51c31fdbada720a51ad6ba3c3982525fbef'
if (!(Test-Path -LiteralPath (Join-Path $runtimePath 'bin/llama-server.exe'))) {
    Expand-Archive -LiteralPath $archive -DestinationPath (Join-Path $runtimePath 'bin') -Force
}
foreach ($model in @(
    @{ Size = '4B'; Model = 'Qwen3-4B-Instruct-2507'; Length = 2497281120L; Revision = 'a06e946bb6b655725eafa393f4a9745d460374c9'; Hash = '3605803b982cb64aead44f6c1b2ae36e3acdb41d8e46c8a94c6533bc4c67e597' },
    @{ Size = '9B'; Model = 'Qwen3.5-9B'; Length = 5680522464L; Revision = '3885219b6810b007914f3a7950a8d1b469d598a5'; Hash = '03b74727a860a56338e042c4420bb3f04b2fec5734175f4cb9fa853daf52b7e8' }
)) {
    if ($Qwen -contains $model.Size) {
        $name = $model.Model
        Get-VerifiedFile "$name-Q4_K_M.gguf" "https://huggingface.co/unsloth/$name-GGUF/resolve/$($model.Revision)/$name-Q4_K_M.gguf" $model.Length $model.Hash
    }
}
if ($Qwen -contains '9B-Q8') {
    Get-VerifiedFile 'Qwen3.5-9B-Q8_0.gguf' 'https://huggingface.co/unsloth/Qwen3.5-9B-GGUF/resolve/3885219b6810b007914f3a7950a8d1b469d598a5/Qwen3.5-9B-Q8_0.gguf' 9527502048L '809626574d0cb43d4becfa56169980da2bb448f2299270f7be443cb89d0a6ae4'
}
Write-Output "Local runtime: $runtimePath"
