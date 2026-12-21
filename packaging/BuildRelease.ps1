$ErrorActionPreference = 'Stop'
Set-Location (Split-Path $PSScriptRoot -Parent)
$version = (Get-Content (Join-Path $PSScriptRoot 'VERSION') -Raw).Trim()
if ($version -notmatch '^v[0-9]+\.[0-9]+\.[0-9]+$') { throw 'Invalid version' }
$name = 'thinkbook16plus-fan-control'
$dist = Join-Path (Get-Location) 'dist'
$packageName = "$name-$version-windows-x64"
$package = Join-Path $dist $packageName
if (Test-Path -LiteralPath $package) { throw 'Package directory already exists; use a clean checkout' }
New-Item -ItemType Directory -Path $package -Force | Out-Null
& ./BuildCurve.ps1 -OutputPath (Join-Path $package 'FanCurve.exe')
& ./RunRegressionTests.ps1
foreach ($file in @('REPLAY.md','LICENSE','ACKNOWLEDGEMENTS.md','PRIVACY.md','THIRD_PARTY_NOTICES.md')) {
    Copy-Item -LiteralPath $file -Destination $package
}
Copy-Item -LiteralPath packaging/QUICKSTART.md -Destination $package
$readme = [IO.File]::ReadAllText((Join-Path (Get-Location) 'README.md'))
$readme = $readme.Replace('](profiles/quiet-2200.json)','](curve-balance.json)').Replace('](packaging/QUICKSTART.md)','](QUICKSTART.md)')
[IO.File]::WriteAllText((Join-Path $package 'README.md'),$readme,[Text.UTF8Encoding]::new($false))
$commit = git rev-parse HEAD
if ($LASTEXITCODE -ne 0) { throw 'Cannot identify source commit' }
"Version: $version`nCommit: $commit`nPlatform: Windows x64`nUnsigned build from project source." | Set-Content -LiteralPath (Join-Path $package 'BUILD-INFO.txt') -Encoding UTF8
# Only the public preset and published documentation belong in the binary archive.
$expected = @('ACKNOWLEDGEMENTS.md','BUILD-INFO.txt','curve-balance.json','FanCurve.exe','LICENSE','PRIVACY.md','QUICKSTART.md','README.md','REPLAY.md','THIRD_PARTY_NOTICES.md')
$actual = @(Get-ChildItem -LiteralPath $package -Force)
if (@($actual | Where-Object { $_.PSIsContainer }).Count -or
    (Compare-Object $expected @($actual | ForEach-Object { $_.Name }))) { throw 'Release file list mismatch' }
$preset = Join-Path $package 'curve-balance.json'
if ((Get-FileHash -LiteralPath $preset).Hash -ne (Get-FileHash -LiteralPath 'profiles\quiet-2200.json').Hash) { throw 'Unexpected profile in release' }
$zip = Join-Path $dist ($packageName + '.zip')
Compress-Archive -LiteralPath $package -DestinationPath $zip
$digest = (Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash.ToLowerInvariant()
"$digest  $packageName.zip" | Set-Content -LiteralPath (Join-Path $dist 'SHA256SUMS.txt') -Encoding ASCII
Write-Output "Created $packageName.zip"
