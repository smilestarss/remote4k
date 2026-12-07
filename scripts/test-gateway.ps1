$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$compiler = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$testExe = Join-Path ([IO.Path]::GetTempPath()) ('Remote4K-gateway-' + [Guid]::NewGuid() + '.exe')
try {
    $flags = @(
        '/nologo', '/target:exe', '/platform:x64', '/warnaserror+', '/codepage:65001', "/out:$testExe",
        '/r:System.dll', '/r:System.Core.dll', '/r:System.Windows.Forms.dll', '/r:System.Net.Http.dll',
        '/r:System.Security.dll', '/r:System.Web.Extensions.dll'
    )
    & $compiler @flags (Join-Path $root 'client/Platform.cs') (Join-Path $root 'client/Gateway.cs') (Join-Path $root 'tests/GatewaySmoke.cs')
    if ($LASTEXITCODE -ne 0) { throw 'Gateway smoke test did not compile.' }
    & $testExe
    if ($LASTEXITCODE -ne 0) { throw 'Gateway smoke test failed.' }
}
finally { Remove-Item -LiteralPath $testExe -ErrorAction SilentlyContinue }
