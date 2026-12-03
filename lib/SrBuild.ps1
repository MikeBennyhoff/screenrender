# SrBuild.ps1 - compiles the C# side (renderer, and optionally the UI) into the session.
#
# The reference list is fussy on purpose: supplying -ReferencedAssemblies REPLACES the
# defaults, so the framework facades have to be named too, and System.Drawing.Common has
# to come in by full path because its simple name does not resolve against the ref pack.

function Initialize-SrAssembly {
    [CmdletBinding()]
    param([switch]$IncludeUi)

    # Everything compiles in ONE Add-Type call, so the choice of whether to include the
    # UI is made once per session and cannot be revisited: the second call would try to
    # redefine the core types.
    $haveCore = [bool]('ScreenRender.Renderer' -as [type])
    $haveUi   = [bool]('ScreenRender.EditorForm' -as [type])
    if ($IncludeUi) {
        if ($haveUi) { return }
        if ($haveCore) {
            throw "The ScreenRender core is already loaded without the UI in this session. " +
                  "Import SrCore.psm1 with -ArgumentList `$true to get the UI, or start a new session."
        }
    } elseif ($haveCore) { return }

    Add-Type -AssemblyName System.Drawing, System.Windows.Forms

    # These implementation assemblies hold types that the public ones only forward to
    # (Bitmap, Graphics, Message), so they must be referenced BY PATH - their simple names
    # do not resolve against the ref pack.
    #
    # Look on disk, not just in the loaded set: whether a given one has been loaded yet
    # depends on what the host happened to touch first, which made this build succeed or
    # fail non-deterministically between otherwise identical runs.
    $fxDir = Split-Path ([System.Windows.Forms.Form].Assembly.Location)
    $byPath = foreach ($name in 'System.Drawing.Common', 'System.Private.Windows.GdiPlus',
                                'System.Private.Windows.Core', 'System.Windows.Forms.Primitives') {
        $asm = [AppDomain]::CurrentDomain.GetAssemblies() |
               Where-Object { $_.GetName().Name -eq $name -and $_.Location } | Select-Object -First 1
        if ($asm) { $asm.Location }
        else {
            # Absent on older runtimes (the GdiPlus/Core split is .NET 9+); skip quietly.
            $onDisk = Join-Path $fxDir "$name.dll"
            if (Test-Path -LiteralPath $onDisk) { $onDisk }
        }
    }
    if (-not ($byPath -match 'System\.Drawing\.Common')) {
        throw "Could not locate System.Drawing.Common (looked in the loaded assemblies and in $fxDir)."
    }

    $refs = @(
        'netstandard', 'System.Runtime', 'System.Collections', 'System.Linq',
        'System.Text.Json', 'System.Text.Encoding.Extensions', 'System.Memory',
        'System.Windows.Forms', 'System.Drawing.Primitives',
        'System.ComponentModel.Primitives', 'System.ComponentModel.TypeConverter',
        'System.ObjectModel', 'System.Text.RegularExpressions',
        'System.Threading', 'System.Threading.Thread', 'System.Runtime.InteropServices',
        'System.IO.FileSystem', 'System.Console', 'System.Diagnostics.Process'
    ) + $byPath

    $sources = @('SrNative.cs', 'SrRender.cs', 'SrSecrets.cs', 'SrScroll.cs')
    if ($IncludeUi) { $sources += 'SrUi.cs' }

    # One Add-Type call: the UI code references the renderer's types at compile time.
    # The files are concatenated, so their `using` directives have to be hoisted to the
    # top and deduplicated - C# rejects a using clause after the first type declaration.
    # The pattern only matches directives (column 0, no parenthesis), never `using (...)`
    # statements inside method bodies.
    $usings = [System.Collections.Generic.List[string]]::new()
    $bodies = foreach ($file in $sources) {
        $text = Get-Content -LiteralPath (Join-Path $PSScriptRoot $file) -Raw
        foreach ($m in [regex]::Matches($text, '(?m)^using\s+[A-Za-z_][\w\.]*\s*;\s*$')) {
            $u = $m.Value.Trim()
            if (-not $usings.Contains($u)) { $usings.Add($u) }
        }
        [regex]::Replace($text, '(?m)^using\s+[A-Za-z_][\w\.]*\s*;\s*\r?\n', '')
    }

    $code = ($usings -join "`n") + "`n" + ($bodies -join "`n")

    # Add-Type -TypeDefinition runs the Roslyn compiler over ~85KB of C# on EVERY
    # invocation - about 1.9s, which was half the wall-clock cost of a one-second
    # screenshot. Compiling once to a DLL and loading that instead costs ~80ms.
    #
    # The cache key is a hash of the exact source text being compiled plus the
    # reference list and runtime version, so it cannot go stale: edit any .cs file
    # and the key changes. Set SCREENRENDER_NO_ASM_CACHE=1 to force a fresh compile.
    if ($env:SCREENRENDER_NO_ASM_CACHE -eq '1') {
        Add-Type -TypeDefinition $code -ReferencedAssemblies $refs -ErrorAction Stop
        return
    }

    $cacheDir = Join-Path $env:LOCALAPPDATA 'ScreenRender\asmcache'
    $key = Get-SrAssemblyKey -Code $code -Refs $refs -IncludeUi:$IncludeUi
    $dll = Join-Path $cacheDir "SrCore-$key.dll"

    if (Test-Path -LiteralPath $dll) {
        try {
            Add-Type -Path $dll -ErrorAction Stop
            return
        } catch {
            # A truncated or unloadable DLL must never wedge the tool: drop it and
            # fall through to a normal compile.
            Write-Verbose "Cached assembly $dll did not load ($($_.Exception.Message)); recompiling."
            Remove-Item -LiteralPath $dll -Force -ErrorAction SilentlyContinue
        }
    }

    try {
        New-Item -ItemType Directory -Force -Path $cacheDir -ErrorAction Stop | Out-Null

        # Compile to a unique name and then move it into place. Two `sr` commands can
        # start at once, and a half-written DLL at the real path would poison every
        # later run.
        $tmp = Join-Path $cacheDir ("SrCore-$key-{0}.tmp" -f [guid]::NewGuid().ToString('N'))
        Add-Type -TypeDefinition $code -ReferencedAssemblies $refs -OutputAssembly $tmp -ErrorAction Stop
        try {
            Move-Item -LiteralPath $tmp -Destination $dll -Force -ErrorAction Stop
        } catch {
            # Someone else won the race and the DLL is already there - use theirs.
            Remove-Item -LiteralPath $tmp -Force -ErrorAction SilentlyContinue
            if (-not (Test-Path -LiteralPath $dll)) { throw }
        }
        Add-Type -Path $dll -ErrorAction Stop
        Remove-SrStaleAssemblies -CacheDir $cacheDir
    } catch {
        # Cache unavailable (read-only profile, disk full, AV lock). Still work,
        # just slowly, rather than failing the capture outright.
        Write-Verbose "Assembly cache unavailable ($($_.Exception.Message)); compiling in memory."
        if (-not ('ScreenRender.Renderer' -as [type])) {
            Add-Type -TypeDefinition $code -ReferencedAssemblies $refs -ErrorAction Stop
        }
    }
}

function Get-SrAssemblyKey {
    <#  Hash of exactly what would be compiled, so the cache self-invalidates the
        moment any .cs file, reference or runtime changes. #>
    param(
        [Parameter(Mandatory)][string]$Code,
        [Parameter(Mandatory)][string[]]$Refs,
        [switch]$IncludeUi
    )
    $salt = "ui=$([bool]$IncludeUi)|clr=$([System.Environment]::Version)|refs=$($Refs -join ';')"
    $sha = [System.Security.Cryptography.SHA256]::Create()
    try {
        $bytes = [System.Text.Encoding]::UTF8.GetBytes($salt + "`n" + $Code)
        (([System.BitConverter]::ToString($sha.ComputeHash($bytes))) -replace '-', '').Substring(0, 16)
    } finally { $sha.Dispose() }
}

function Remove-SrStaleAssemblies {
    <#  The cache holds at most a couple of live DLLs (core, and core+UI). Old keys
        are dead weight once the sources move on. A DLL loaded by a running process
        is locked, so failures here are expected and ignored. #>
    param([Parameter(Mandatory)][string]$CacheDir)
    $cutoff = (Get-Date).AddDays(-30)
    Get-ChildItem -LiteralPath $CacheDir -Filter 'SrCore-*' -File -ErrorAction SilentlyContinue |
        Where-Object { $_.LastWriteTime -lt $cutoff -or ($_.Extension -eq '.tmp' -and $_.LastWriteTime -lt (Get-Date).AddHours(-1)) } |
        ForEach-Object { Remove-Item -LiteralPath $_.FullName -Force -ErrorAction SilentlyContinue }
}
