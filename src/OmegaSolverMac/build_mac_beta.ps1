# ============================================================
#  OmegaSolver v5.1.0-BETA para macOS
#  Compilacion cruzada -> .app de macOS
#  Sin Xcode, sin Mac, sin emulador: solo dotnet publish.
#  Uso:  pwsh -File build_mac_beta.ps1
# ============================================================
param([switch]$SkipPublish)
$ErrorActionPreference = 'Stop'
$proj = Join-Path $PSScriptRoot 'OmegaSolverMac.csproj'
$dist = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../../artifacts/dist_mac'))
$stamp = Get-Date -Format 'yyyyMMdd'
Write-Host '== OmegaSolver v5.1.0-BETA para macOS ==' -ForegroundColor Yellow

Add-Type -AssemblyName System.IO.Compression

function Set-ZipUnixMetadata {
    param([IO.Stream]$Stream, [System.Collections.IDictionary]$Modes)

    # ZipArchive usa el host local. Ajustar el directorio central ZIP32 sin tocar los datos.
    $reader = [IO.BinaryReader]::new($Stream, [Text.Encoding]::UTF8, $true)
    $writer = [IO.BinaryWriter]::new($Stream, [Text.Encoding]::UTF8, $true)
    try {
        $Stream.Position = $Stream.Length - 22
        if ($reader.ReadUInt32() -ne 0x06054b50) { throw 'No se encontro el fin del ZIP.' }
        $Stream.Position += 6
        if ($reader.ReadUInt16() -ne $Modes.Count) { throw 'Cantidad inesperada de entradas ZIP.' }
        $Stream.Position += 4
        $directoryOffset = $reader.ReadUInt32()
        if ($directoryOffset -eq [uint32]::MaxValue) { throw 'El paquete supera el limite ZIP32.' }

        $Stream.Position = $directoryOffset
        for ($i = 0; $i -lt $Modes.Count; $i++) {
            $start = $Stream.Position
            if ($reader.ReadUInt32() -ne 0x02014b50) { throw 'Directorio central ZIP invalido.' }
            $Stream.Position = $start + 28
            $nameLength = $reader.ReadUInt16()
            $extraLength = $reader.ReadUInt16()
            $commentLength = $reader.ReadUInt16()
            $Stream.Position = $start + 46
            $name = [Text.Encoding]::UTF8.GetString($reader.ReadBytes($nameLength))
            if (-not $Modes.Contains($name)) { throw "Entrada ZIP inesperada: $name" }
            $Stream.Position = $start + 5
            $writer.Write([byte]3)
            $Stream.Position = $start + 38
            $attributes = [uint32]$Modes[$name] -shl 16
            if ($name.EndsWith('/')) { $attributes = $attributes -bor 0x10 }
            $writer.Write([uint32]$attributes)
            $Stream.Position = $start + 46 + $nameLength + $extraLength + $commentLength
        }
    } finally {
        $writer.Dispose()
        $reader.Dispose()
    }
}

function New-MacBundleZip {
    param([string]$AppDir, [string]$ZipPath)

    $bundle = [IO.Path]::GetFileName($AppDir)
    $modes = [ordered]@{}
    $pending = [Collections.Generic.Stack[IO.FileSystemInfo]]::new()
    $pending.Push([IO.DirectoryInfo]::new($AppDir))
    $unixMode = [IO.File].GetMethod('GetUnixFileMode', [type[]]@([string]))

    $temporaryZip = "$ZipPath.$([guid]::NewGuid()).tmp"
    try {
        $stream = [IO.File]::Open($temporaryZip, [IO.FileMode]::CreateNew)
        try {
            $archive = [IO.Compression.ZipArchive]::new($stream, [IO.Compression.ZipArchiveMode]::Create, $true)
            try {
                while ($pending.Count -gt 0) {
                    $item = $pending.Pop()
                    if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) {
                        throw "No se empaquetan enlaces: $($item.FullName)"
                    }
                    $relative = $item.FullName.Substring($AppDir.Length).Replace([IO.Path]::DirectorySeparatorChar, '/')
                    if ($relative.Contains('\')) { throw "Nombre incompatible con el ZIP: $relative" }
                    $name = $bundle + $relative
                    if ($item -is [IO.DirectoryInfo]) {
                        $name += '/'
                        $modes.Add($name, 0x41ED) # directorio 0755
                        [void]$archive.CreateEntry($name)
                        foreach ($child in $item.EnumerateFileSystemInfos()) { $pending.Push($child) }
                        continue
                    }
                    $source = [IO.File]::OpenRead($item.FullName)
                    try {
                        $hasShebang = $source.ReadByte() -eq 35 -and $source.ReadByte() -eq 33
                        $source.Position = 0
                        $hasExecuteBit = $unixMode -and [Environment]::OSVersion.Platform -eq [PlatformID]::Unix -and
                            ($unixMode.Invoke($null, @($item.FullName)) -band 0x49) -ne 0
                        $isExecutable = $relative.StartsWith('/Contents/MacOS/', [StringComparison]::Ordinal) -or
                            $hasExecuteBit -or $hasShebang -or $item.Extension -in @('.sh', '.bash', '.zsh', '.command')
                        $mode = if ($isExecutable) { 0x81ED } else { 0x81A4 } # 0755 / 0644
                        $modes.Add($name, $mode)
                        $entry = $archive.CreateEntry($name)
                        $destination = $entry.Open()
                        try { $source.CopyTo($destination) } finally { $destination.Dispose() }
                    } finally {
                        $source.Dispose()
                    }
                }
            } finally {
                $archive.Dispose()
            }
            Set-ZipUnixMetadata -Stream $stream -Modes $modes
        } finally {
            $stream.Dispose()
        }
        Move-Item -LiteralPath $temporaryZip -Destination $ZipPath -Force
    } finally {
        if (Test-Path -LiteralPath $temporaryZip) { Remove-Item -LiteralPath $temporaryZip }
    }
}

# RAM baja: compilador classic (sin Roslyn server) y MSBuild en un solo nodo.
$lowRamFlags = @('-p:UseSharedCompilation=false', '-m:1', '-nodeReuse:false')

$rids = @(
    @{ rid = 'osx-arm64'; note = 'Apple Silicon (M1/M2/M3/M4)' },
    @{ rid = 'osx-x64';   note = 'Intel' }
)

foreach ($target in $rids) {
    $rid = $target.rid
    if ($SkipPublish) { continue }
    Write-Host ("==> publish {0}  ({1})" -f $rid, $target.note) -ForegroundColor Cyan
    dotnet publish $proj -c Release -r $rid --self-contained true `
        -p:PublishSingleFile=true `
        -p:IncludeNativeLibrariesForSelfExtract=true `
        -p:EnableCompressionInSingleFile=true `
        @lowRamFlags
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish fallo para $rid" }
}

# ---------- empaquetado .app ----------
foreach ($target in $rids) {
    $rid = $target.rid
    $exe = Join-Path $PSScriptRoot ("bin/Release/net10.0/{0}/publish/OmegaSolver" -f $rid)
    if (-not (Test-Path -LiteralPath $exe -PathType Leaf)) { throw "No se encontro el binario: $exe" }

    $appDir = Join-Path $dist ("OmegaSolver_Beta_{0}_{1}.app" -f $stamp, $rid)
    $macOs = Join-Path $appDir 'Contents/MacOS'
    $resources = Join-Path $appDir 'Contents/Resources'
    New-Item -ItemType Directory -Force -Path $macOs, $resources | Out-Null

    Copy-Item -LiteralPath $exe -Destination (Join-Path $macOs 'OmegaSolver') -Force

    # Info.plist con identificador, version y descripcion
    $plist = @'
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
    <key>CFBundleName</key>              <string>OmegaSolver</string>
    <key>CFBundleDisplayName</key>       <string>OmegaSolver</string>
    <key>CFBundleIdentifier</key>        <string>com.omegaalpha10.omegasolver</string>
    <key>CFBundleVersion</key>           <string>5.1.0</string>
    <key>CFBundleShortVersionString</key><string>5.1.0-beta-macos</string>
    <key>CFBundleExecutable</key>        <string>OmegaSolver</string>
    <key>CFBundlePackageType</key>       <string>APPL</string>
    <key>CFBundleInfoDictionaryVersion</key> <string>6.0</string>
    <key>LSMinimumSystemVersion</key>    <string>11.0</string>
    <key>NSHighResolutionCapable</key>   <true/>
    <key>LSApplicationCategoryType</key> <string>public.app-category.utilities</string>
    <key>NSHumanReadableCopyright</key>  <string>Copyright (C) 2026 OmegaAlpha10 - GPLv3</string>
</dict>
</plist>
'@
    Set-Content -LiteralPath (Join-Path $appDir 'Contents/Info.plist') -Value $plist -Encoding UTF8

    $zip = [IO.Path]::ChangeExtension($appDir, '.zip')
    New-MacBundleZip -AppDir $appDir -ZipPath $zip
    Write-Host ("    empaquetado: " + $zip) -ForegroundColor DarkCyan
}

# ---------- LEEME para testers ----------
$leeme = Join-Path $dist 'LEEME_TESTERS_MAC.txt'
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'LEEME_TESTERS_MAC.txt') -Destination $leeme -Force

Write-Host ''
Write-Host '== LISTO ==' -ForegroundColor Green
Write-Host ("Salida: " + $dist)
Get-ChildItem -LiteralPath $dist | Format-Table Name, @{L='MB';E={ if ($_.PSIsContainer) { '' } else { [math]::Round($_.Length/1MB,1) } }}
Write-Host 'Envia a cada tester el ZIP de su arquitectura + LEEME_TESTERS_MAC.txt.'
