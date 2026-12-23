param([Parameter(Mandatory = $true)][string]$Apk)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression.FileSystem

function Test-Ciadpi($Entry, $Class, $Machine) {
    $name = $Entry.FullName
    $reader = [IO.BinaryReader]::new($Entry.Open())
    try {
        # ELF32 и ELF64: одинаковое начало, разные размеры адресов и смещения.
        $is64 = $Class -eq 2
        $size = if ($is64) { 64 } else { 52 }
        $h = $reader.ReadBytes($size)
        if ($h.Length -ne $size -or [BitConverter]::ToUInt32($h, 0) -ne 0x464c457f -or $h[5] -ne 1) {
            throw "${name}: expected little-endian ELF"
        }
        if ($h[4] -ne $Class -or [BitConverter]::ToUInt16($h, 18) -ne $Machine) {
            throw "${name}: expected ELF class=$Class machine=$Machine"
        }
        if ([BitConverter]::ToUInt16($h, 16) -ne 3) { throw "${name}: expected ET_DYN (PIE)" }
        if ($is64) {
            $start = [BitConverter]::ToUInt64($h, 24)
            $offset = [BitConverter]::ToUInt64($h, 32)
            $stride = 56
        } else {
            $start = [BitConverter]::ToUInt32($h, 24)
            $offset = [BitConverter]::ToUInt32($h, 28)
            $stride = 32
        }
        $count = [BitConverter]::ToUInt16($h, $size - 8)
        if ([BitConverter]::ToUInt16($h, $size - 10) -ne $stride -or $offset -lt $size -or
            $offset -gt 1MB -or $offset + $count * $stride -gt $Entry.Length) {
            throw "${name}: invalid program header table"
        }
        # Поток ZIP не поддерживает Seek. Читаем только до конца таблицы.
        $null = $reader.ReadBytes($offset - $size)
        $interp = $false
        for ($i = 0; $i -lt $count; $i++) {
            $ph = $reader.ReadBytes($stride)
            if ($ph.Length -ne $stride) { throw "${name}: truncated program header" }
            if ([BitConverter]::ToUInt32($ph, 0) -eq 3) { $interp = $true }
        }
        if ($start -eq 0 -or !$interp) { throw "${name}: invalid PIE (entry=$start, PT_INTERP=$interp)" }
        Write-Host "  ${name}: class=$Class machine=$Machine entry=$start PT_INTERP OK, hev OK"
    } finally { $reader.Dispose() }
}

$zip = [IO.Compression.ZipFile]::OpenRead((Resolve-Path -LiteralPath $Apk).ProviderPath)
try {
    foreach ($abi in @(
        @{ Name = 'arm64-v8a'; Class = 2; Machine = 183 },
        @{ Name = 'armeabi-v7a'; Class = 1; Machine = 40 },
        @{ Name = 'x86_64'; Class = 2; Machine = 62 }
    )) {
        $dir = "lib/$($abi.Name)"
        foreach ($file in 'libhev-socks5-tunnel.so', 'libciadpi.so') {
            $entry = $zip.GetEntry("$dir/$file")
            if (!$entry -or !$entry.Length) { throw "$dir/$file missing or empty in APK" }
            if ($file -eq 'libciadpi.so') { Test-Ciadpi $entry $abi.Class $abi.Machine }
        }
    }
    foreach ($asset in 'assets/mobile.html', 'assets/tv.css', 'assets/tv.js') {
        if (!$zip.GetEntry($asset).Length) { throw "Missing or empty: $asset" }
    }
    Write-Host '  Android UI: mobile.html, tv.css, tv.js OK'
} finally { $zip.Dispose() }
