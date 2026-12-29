param([Parameter(Mandatory)][string]$Csv,[Parameter(Mandatory)][string]$Profile,[Parameter(Mandatory)][string]$OutputDir,
      [ValidateSet('Auto','Factory','Custom','Balance','Quiet','Performance','Geek','Linked')][string]$Mode='Auto',[switch]$UseRecordedTach)
$ErrorActionPreference='Stop'
$src=Join-Path $PSScriptRoot 'FanCurve.cs'
$testDir=Join-Path $PSScriptRoot 'simulation'
New-Item -ItemType Directory -Force -Path $testDir,$OutputDir | Out-Null
if(Test-Path -LiteralPath (Join-Path $testDir 'curve-recovery.json')){throw 'Existing marker in simulation directory'}
$compiler=Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$refs=@('System.dll','System.Core.dll','System.Xml.dll','Microsoft.CSharp.dll','System.Drawing.dll','System.Management.dll','System.Windows.Forms.dll','System.Web.Extensions.dll','System.Windows.Forms.DataVisualization.dll')
$testExe=Join-Path $testDir 'Replay.exe'
$params=@('/nologo','/target:exe','/platform:x64','/main:Replay',('/out:'+$testExe))
foreach($reference in $refs){$params+='/r:'+$reference}
$params+=('/resource:'+(Join-Path $PSScriptRoot 'profiles\quiet-2200.json')+',FanCurve.Preset')
foreach($part in 'StockProfiles.cs','ModeLink.cs','AcPolicy.cs','PowerWatch.cs','EmergencyCooling.cs','OemSensors.cs','OemTrace.cs','IpfReader.cs','BoardPolicy.cs','FanPlan.cs','ControlTables.cs','CurveEditor.cs','ForceEditor.cs','TemperatureWindow.cs','SensorView.cs'){
    $params+=(Join-Path $PSScriptRoot $part)
}
& $compiler @params $src (Join-Path $PSScriptRoot 'Replay.cs')
if($LASTEXITCODE -ne 0){throw 'Replay build failed'}
foreach($i in 0,1) {
  $arguments=@($Csv,$Profile,(Join-Path $OutputDir "replay-$i.csv"),$i,$Mode)
  if($UseRecordedTach){$arguments+='--recorded-tach'}
  & $testExe @arguments
  if($LASTEXITCODE -ne 0){throw 'Replay failed'}
}
