param([string]$OutputPath = (Join-Path $PSScriptRoot 'FanCurve.exe'))
$ErrorActionPreference='Stop'
$compiler=Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'

$references=@('System.dll','System.Core.dll','System.Xml.dll','Microsoft.CSharp.dll','System.Drawing.dll','System.Management.dll','System.Windows.Forms.dll','System.Web.Extensions.dll','System.Windows.Forms.DataVisualization.dll')
$parameters=@('/nologo','/target:winexe','/platform:x64',('/out:'+(Join-Path $PSScriptRoot 'FanCurve.exe')),('/win32manifest:'+(Join-Path $PSScriptRoot 'FanCurve.manifest')))
$parameters[3]='/out:'+$outputPath
$parameters+=('/win32icon:'+(Join-Path $PSScriptRoot 'assets\fan.ico'))
$parameters+=('/resource:'+(Join-Path $PSScriptRoot 'assets\fan.ico')+',FanCurve.Icon')
foreach($reference in $references){$parameters+=('/r:'+$reference)}
$parameters+=(Join-Path $PSScriptRoot 'FanCurve.cs')
$parameters+=('/resource:'+(Join-Path $PSScriptRoot 'profiles\quiet-2200.json')+',FanCurve.Preset')
foreach($part in 'StockProfiles.cs','ModeLink.cs','AcPolicy.cs','PowerWatch.cs','EmergencyCooling.cs','OemSensors.cs','OemTrace.cs','IpfReader.cs','BoardPolicy.cs','FanPlan.cs','ControlTables.cs','CurveEditor.cs','ForceEditor.cs','TemperatureWindow.cs','SensorView.cs'){
    $parameters+=(Join-Path $PSScriptRoot $part)
}
# Build a separate watchdog using the same hardware safety implementation.
# Its startup entry point only accepts policy management and watchdog commands.
$bin=Join-Path $PSScriptRoot 'build'
New-Item -ItemType Directory -Force -Path $bin | Out-Null
$policy=Join-Path $bin 'FanACPolicy.exe'
$guardArgs=@('/nologo','/target:exe','/platform:x64','/main:FanACPolicy.Program','/define:POLICY_PACKAGE',('/out:'+$policy))
$guardArgs+=$parameters[5..($parameters.Length-1)]
$guardArgs+=Join-Path $PSScriptRoot 'packaging\FanACPolicy.cs'
& $compiler @guardArgs
if($LASTEXITCODE -ne 0){throw 'Policy build failed'}
& $policy --self-test
if($LASTEXITCODE -ne 0){throw 'Policy self-test failed'}
$fingerprint=Join-Path $bin 'policy.sha256'
(Get-FileHash -LiteralPath $policy -Algorithm SHA256).Hash | Set-Content -LiteralPath $fingerprint -Encoding ASCII
$parameters+=('/resource:'+$fingerprint+',FanCurve.PolicyDigest')
& $compiler @parameters
if($LASTEXITCODE -ne 0){throw 'Build failed'}
Write-Output "Built $outputPath"
