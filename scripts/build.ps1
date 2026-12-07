[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$BrokerUrl,
    [string]$OutputDirectory
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
if (-not $OutputDirectory) { $OutputDirectory = Join-Path $root 'dist' }
$origin = [Uri]$BrokerUrl
if ($origin.Scheme -ne 'https' -or $origin.AbsolutePath -ne '/' -or $origin.UserInfo -or
    $origin.Query -or $origin.Fragment -or $origin.Authority -notmatch '^[A-Za-z0-9.-]+(:[0-9]+)?$') {
    throw 'BrokerUrl must be a plain HTTPS origin, such as https://remote.example.com.'
}
$broker = $origin.GetLeftPart([UriPartial]::Authority)
$framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
$compiler = Join-Path $framework 'csc.exe'
if (-not (Test-Path -LiteralPath $compiler)) { throw 'The Windows .NET Framework compiler could not be found.' }
$version = [Microsoft.Win32.Registry]::LocalMachine.OpenSubKey('SOFTWARE\Microsoft\NET Framework Setup\NDP\v4\Full')
if (-not $version -or [int]$version.GetValue('Release', 0) -lt 528040) { throw '.NET Framework 4.8 or later is required.' }
$null = New-Item -ItemType Directory -Force -Path $OutputDirectory
$output = Join-Path ([IO.Path]::GetFullPath($OutputDirectory)) 'Remote4K.exe'
$config = Join-Path ([IO.Path]::GetTempPath()) ('Remote4K-' + [Guid]::NewGuid() + '.cs')
try {
    $source = 'namespace Remote4K { static class BuildConfig { internal const string BrokerOrigin = "' + $broker + '"; } }'
    [IO.File]::WriteAllText($config, $source)
    $client = Join-Path $root 'client'
    $code = @(Get-ChildItem -LiteralPath $client -Filter '*.cs' | ForEach-Object { $_.FullName })
    $manifest = Join-Path $client 'app.manifest'
    $flags = @(
        '/nologo', '/target:winexe', '/platform:x64', '/optimize+', '/warnaserror+', '/codepage:65001',
        "/out:$output", "/win32manifest:$manifest", '/r:System.dll', '/r:System.Core.dll',
        '/r:System.Drawing.dll', '/r:System.Windows.Forms.dll', '/r:System.Net.Http.dll',
        '/r:System.Security.dll', '/r:System.Web.Extensions.dll'
    )
    & $compiler @flags @code $config
    if ($LASTEXITCODE -ne 0) { throw 'Remote4K did not compile.' }
    $digest = (Get-FileHash -LiteralPath $output -Algorithm SHA256).Hash.ToLowerInvariant()
    Set-Content -LiteralPath (Join-Path $OutputDirectory 'SHA256SUMS.txt') -Encoding Ascii -Value "$digest  Remote4K.exe"
}
finally { Remove-Item -LiteralPath $config -ErrorAction SilentlyContinue }
