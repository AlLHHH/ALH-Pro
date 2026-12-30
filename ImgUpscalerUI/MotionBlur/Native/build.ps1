# ALH Frame 5.1, ABI 2. Desktop optimizations on AlLHHH/ALH-Frame native
# 22dc7b1e689142b8faca811c9beb6815700b4f93.
# Run with MinGW-w64 x64 GCC 16.2 on PATH. No AVX or external runtime required.
param([string]$OutputDirectory = (Split-Path -Parent $PSScriptRoot))
$ErrorActionPreference = "Stop"
$out = Join-Path (Resolve-Path -LiteralPath $OutputDirectory).Path 'alhframe.dll'
Push-Location -LiteralPath $PSScriptRoot
try {
    $fp = g++.exe '-print-file-name=CRT_fp10.o'
    # Preserve the rounding of the individual float operations in the sampler.
    $buildId = '-DALH_BUILD_ID="g83c733a7.desktop1"'
    if (!$PSNativeCommandArgumentPassing -or $PSNativeCommandArgumentPassing -eq 'Legacy') {
        $buildId = $buildId.Replace('"', '\"')
    }
    # MinGW hashes the output path for its default preferred image base.
    # Keep the original DLL's preferred base across directories, with ASLR.
    $link = '-Wl,--no-insert-timestamp,--image-base,0x222640000,--dynamicbase,--high-entropy-va'
    g++.exe -std=c++17 -O3 -march=x86-64 -ffp-contract=off -fno-math-errno -DNDEBUG -DALH_EMBEDDED $buildId -static -shared -s $link -o $out alhift.cpp alhift_lib.cpp $fp
    if ($LASTEXITCODE -ne 0) { throw "ALH Frame build failed" }
}
finally { Pop-Location }
