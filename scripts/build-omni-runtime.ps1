# Builds the OmniLink sidecar and the Java runtime it needs, then proves the runtime can actually run it.
#
# The runtime is bundled rather than required: a dependency the user has to install and keep working is a
# support case waiting to happen, and a version we build is one a Java update cannot change underneath us.
param(
    [string]$OutDir = ""
)
$ErrorActionPreference = "Stop"
$root = Resolve-Path (Join-Path $PSScriptRoot "..")
if ([string]::IsNullOrWhiteSpace($OutDir)) { $OutDir = Join-Path $root "artifacts\omni" }
Push-Location $root
try {
    Write-Host "building the sidecar jar"
    & gradle -p omni-sidecar --no-daemon --console=plain fatJar
    if ($LASTEXITCODE -ne 0) { throw "gradle fatJar failed" }

    $jar = Get-ChildItem (Join-Path $root "omni-sidecar\build\libs") -Filter "*-all.jar" -ErrorAction SilentlyContinue |
        Select-Object -First 1
    if (-not $jar) { throw "no fat jar was produced" }

    $javaHome = $env:JAVA_HOME
    if ([string]::IsNullOrWhiteSpace($javaHome)) { throw "JAVA_HOME is not set; the build needs a JDK 17" }
    $jlink = Join-Path $javaHome "bin\jlink.exe"
    if (-not (Test-Path $jlink)) { throw "no jlink at $jlink" }

    New-Item -ItemType Directory -Force -Path $OutDir | Out-Null
    $runtime = Join-Path $OutDir "omni-runtime"
    if (Test-Path $runtime) { Remove-Item $runtime -Recurse -Force }

    Write-Host "building the runtime image"
    # jdk.crypto.ec is not optional here: the transport generates P-256 keys and signs with ECDSA, and
    # without that module the sidecar dies at startup with "EC KeyPairGenerator not available". The smoke
    # run below is what found it - a jlink image fails at run time, not at build time.
    & $jlink --add-modules java.base,java.logging,jdk.crypto.ec --strip-debug --no-header-files --no-man-pages --compress=2 --output $runtime
    if ($LASTEXITCODE -ne 0) { throw "jlink failed" }

    Copy-Item $jar.FullName (Join-Path $OutDir "omni-sidecar.jar") -Force

    # The point of the smoke run: a jlink image with a missing module fails at run time, not at build time,
    # and that failure would land on his machine as "the card says unavailable" with no explanation.
    $data = Join-Path $env:TEMP ("omni-smoke-" + [guid]::NewGuid().ToString("N"))
    $stdout = Join-Path $env:TEMP ("omni-smoke-" + [guid]::NewGuid().ToString("N") + ".out")
    $proc = Start-Process -FilePath (Join-Path $runtime "bin\java.exe") `
        -ArgumentList @("-jar", (Join-Path $OutDir "omni-sidecar.jar"), "--data", $data, "--port", "0", "--bind", "127.0.0.1") `
        -RedirectStandardOutput $stdout -PassThru -NoNewWindow
    $hello = $null
    for ($i = 0; $i -lt 40; $i++) {
        Start-Sleep -Milliseconds 500
        if (Test-Path $stdout) {
            $line = Get-Content $stdout -ErrorAction SilentlyContinue | Where-Object { $_ -like '*"kind":"hello"*' } | Select-Object -First 1
            if ($line) { $hello = $line; break }
        }
        if ($proc.HasExited) { break }
    }
    if (-not $proc.HasExited) { Stop-Process -Id $proc.Id -Force -ErrorAction SilentlyContinue }
    if (-not $hello) {
        $tail = if (Test-Path $stdout) { (Get-Content $stdout -Tail 20) -join "`n" } else { "no output" }
        throw "the bundled runtime could not start the sidecar. Output:`n$tail"
    }
    Write-Host ("bundled runtime smoke run: " + $hello)
    $size = (Get-ChildItem $runtime -Recurse -File | Measure-Object -Property Length -Sum).Sum
    Write-Host ("runtime size: " + [math]::Round($size / 1MB, 1) + " MB")
}
finally {
    Pop-Location
}
