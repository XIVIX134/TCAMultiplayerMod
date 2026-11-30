[CmdletBinding()]
param([Parameter(Mandatory=$true)][string]$OutputDirectory)
$ErrorActionPreference = 'Stop'
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$dest = [IO.Path]::GetFullPath($OutputDirectory)
if ([IO.Path]::GetPathRoot($dest) -ine 'C:\') { throw 'Native metadata output must be on C:.' }
if (Test-Path -LiteralPath $dest) { throw 'Choose a fresh native metadata evidence directory.' }
New-Item -ItemType Directory -Path $dest | Out-Null
$nativePath = Join-Path $repo 'libs/Assembly-CSharp.dll'
$nativeHash = (Get-FileHash -LiteralPath $nativePath).Hash
if ($nativeHash -ne '5DA3CCAAF1E10502EED0812A20BBE255B2C8B2566672D79193661441A80D9D8B') {
    # Keep the supported game hash explicit. A new engine needs an inspected
    # contract rather than an assumption that absent Radar means unequipped.
    throw "Unsupported native assembly: $nativeHash"
}
[Reflection.Assembly]::LoadFrom((Join-Path $repo 'libs/Mono.Cecil.dll')) | Out-Null
$assembly = [Mono.Cecil.AssemblyDefinition]::ReadAssembly($nativePath)
try {
    function Require([bool]$condition, [string]$message) { if (!$condition) { throw $message } }
    function NativeType([string]$name) {
        $result = $assembly.MainModule.Types | Where-Object FullName -eq $name
        Require ($null -ne $result) "Missing native type $name"
        return $result
    }
    function NativeMethod($type, [string]$name) {
        $result = @($type.Methods | Where-Object Name -eq $name)
        Require ($result.Count -eq 1) "Expected one $($type.FullName)::$name"
        return $result[0]
    }
    function Calls($method, [string]$type, [string]$name) {
        return @($method.Body.Instructions | Where-Object {
            $_.Operand -is [Mono.Cecil.MethodReference] -and $_.Operand.DeclaringType.FullName -eq $type -and $_.Operand.Name -eq $name
        })
    }
    $aircraft = NativeType 'Falcon.UniversalAircraft.UniAircraft'
    $aircraftData = NativeType 'Falcon.UniversalAircraft.UniAircraftData'
    $radar = NativeType 'Falcon.Targeting.Radar'
    $radarData = NativeType 'Falcon.Targeting.RadarData'
    $awake = NativeMethod $aircraft 'Awake'
    $initialize = NativeMethod $aircraft 'InitializeAircraft'
    $dataCtor = NativeMethod $aircraftData '.ctor'
    $lock = NativeMethod $radar 'LockTarget'
    $activate = NativeMethod $radar 'ActivateRadar'
    $deactivate = NativeMethod $radar 'DeactivateRadar'
    Require ((Calls $awake $radar.FullName '.ctor').Count -eq 1) 'Awake must allocate native Radar.'
    Require ((Calls $initialize $radar.FullName '.ctor').Count -eq 1) 'InitializeAircraft must allocate native Radar.'
    Require ((Calls $initialize $radar.FullName 'Initialize').Count -eq 1) 'InitializeAircraft must initialize the allocated native Radar.'
    Require ((Calls $dataCtor $radarData.FullName '.ctor').Count -eq 1) 'UniAircraftData must default to a RadarData instance.'
    Require (@($aircraftData.Fields | Where-Object { $_.Name -eq 'Radar' -and $_.FieldType.FullName -eq $radarData.FullName }).Count -eq 1) 'Native Radar data contract changed.'
    $expectedRadarFields = @('Name','MountPoint','Domain','MaxRange','EffectiveRange','MinAltitude','Detectability','FieldOfView')
    Require (@(Compare-Object @($radarData.Fields.Name) $expectedRadarFields).Count -eq 0) 'RadarData changed; reassess whether absent radar is supported.'
    Require ((Calls $lock 'UnityEngine.Time' 'get_time').Count -eq 1) 'LockTarget lock-time behavior changed.'
    Require (@($lock.Body.Instructions | Where-Object {
        $_.OpCode.Code.ToString() -eq 'Stfld' -and $_.Operand.Name -eq 'lastLockTime'
    }).Count -eq 1) 'LockTarget must write native lastLockTime.'
    Require ((Calls $deactivate $radar.FullName 'ResetRadar').Count -eq 1) 'Deactivation reset behavior changed.'
    $selected = @($awake, $initialize, $dataCtor, $lock, $activate, $deactivate)
    $lines = foreach ($method in $selected) {
        "METHOD $($method.FullName)"
        foreach ($instruction in $method.Body.Instructions) { $instruction.ToString() }
    }
    $lines | Set-Content -LiteralPath (Join-Path $dest 'native-il.txt')
    [ordered]@{
        AssemblySHA256 = $nativeHash
        NativeRadarDataFields = $expectedRadarFields
        MissingRadarIsSupportedNoEquipmentState = $false
        NativeLockTargetWritesCurrentTime = $true
        NativeExecution = $false
        Explanation = 'Pinned native metadata/IL inspection only. Native Awake and InitializeAircraft allocate Radar; RadarData has no absent/equipped flag. Matching locks must skip LockTarget to retain native lock time.'
    } | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $dest 'native-api.json')
    Copy-Item -LiteralPath $PSCommandPath -Destination $dest
    Write-Output "PASS native radar allocation/data/lock-time metadata contract; SHA256 $nativeHash. No Unity execution."
}
finally { $assembly.Dispose() }
