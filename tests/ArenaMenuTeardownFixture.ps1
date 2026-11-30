[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$OutputDirectory,
    [string]$NativeSourcePath = 'C:/Users/Asser/.t3/archives/TinyCombatArenaMP/consistency-repair-2026-10-24/native-ArenaMenuUI.cs',
    [string]$BeforeArchivePath = 'C:/Users/Asser/.t3/archives/TinyCombatArenaMP/consistency-repair-2026-10-24/candidate-08/source.zip'
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$ownedRoot = [IO.Path]::GetFullPath('C:/Users/Asser/.t3/archives/TinyCombatArenaMP/consistency-repair-2026-10-24/navigation-autonomy-r5/arena-menu')
$dest = [IO.Path]::GetFullPath($OutputDirectory)
if ([IO.Path]::GetPathRoot($dest) -ine 'C:\' -or !$dest.StartsWith($ownedRoot + '\', [StringComparison]::OrdinalIgnoreCase)) {
    throw "All output must be in a fresh run subdirectory beneath $ownedRoot"
}
if (Test-Path -LiteralPath $dest) { throw 'Use a fresh evidence directory; earlier failures are never overwritten.' }
New-Item -ItemType Directory -Path $dest | Out-Null
$manifest = [Collections.Generic.List[object]]::new()
$extractions = [Collections.Generic.List[object]]::new()
$runs = [Collections.Generic.List[object]]::new()
$result = [ordered]@{ Succeeded = $false; Error = $null; RunDirectory = $dest; Modes = @(); NativeGameExecuted = $false; SharedBuildExecuted = $false }

function Save-Json([string]$name, $value) {
    [IO.File]::WriteAllText((Join-Path $dest $name), ($value | ConvertTo-Json -Depth 12))
}
function Snapshot-File([string]$origin, [string]$name) {
    $origin = [IO.Path]::GetFullPath($origin)
    $hash = (Get-FileHash -LiteralPath $origin -Algorithm SHA256).Hash
    $target = Join-Path $dest $name
    Copy-Item -LiteralPath $origin -Destination $target
    if ((Get-FileHash -LiteralPath $target).Hash -ne $hash -or (Get-FileHash -LiteralPath $origin).Hash -ne $hash) {
        throw "Input drifted during snapshot: $origin"
    }
    $manifest.Add([ordered]@{ Source = $origin; Snapshot = $target; SHA256 = $hash })
    return $target
}
function Snapshot-Entry($zip, [string]$entryName, [string]$name) {
    $entry = $zip.GetEntry($entryName)
    if (!$entry) { throw "Missing archive entry $entryName" }
    $target = Join-Path $dest $name
    $inputStream = $entry.Open()
    try {
        $outputStream = [IO.File]::Create($target)
        try { $inputStream.CopyTo($outputStream) } finally { $outputStream.Dispose() }
    } finally { $inputStream.Dispose() }
    $manifest.Add([ordered]@{ Source = "$BeforeArchivePath!$entryName"; Snapshot = $target; SHA256 = (Get-FileHash -LiteralPath $target).Hash })
    return $target
}
function Parse-Source([string]$path, [switch]$AllowArchivedToolNotice) {
    $source = [IO.File]::ReadAllText($path)
    $syntaxInput = $source
    if ($AllowArchivedToolNotice) {
        # The archived decompiler stdout ends with an ilspy update notice.
        # Retain/hash that entire raw file; exclude only this exact known suffix
        # from parsing. Source offsets/text before it remain entirely unchanged.
        $notice = [regex]::Match($source, "(?m)^You are not using the latest version of the tool, please update\.\r?\nLatest version is '[^']+' \(yours is '[^']+'\)\s*\z")
        if ($notice.Success) {
            $syntaxInput = $source.Substring(0, $notice.Index)
            Save-Json 'native-source-trailer.json' @{ SourceSnapshot = $path; ParseLength = $notice.Index; ExcludedSuffix = $notice.Value; Reason = 'Known decompiler update notice, outside the C# class; raw source retained unchanged.' }
        }
    }
    $tree = [Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree]::ParseText($syntaxInput)
    $errors = @($tree.GetDiagnostics() | Where-Object Severity -eq Error)
    if ($errors.Count) { throw "Syntax errors in ${path}: $($errors -join '; ')" }
    return [pscustomobject]@{ Path = $path; Text = $source; Root = $tree.GetRoot(); Tree = $tree }
}
function Get-Method($parsed, [string]$className, [string]$methodName) {
    $nodes = @($parsed.Root.DescendantNodes() | Where-Object {
        $_ -is [Microsoft.CodeAnalysis.CSharp.Syntax.MethodDeclarationSyntax] -and
        $_.Identifier.ValueText -eq $methodName -and $_.Parent.Identifier.ValueText -eq $className
    })
    if ($nodes.Count -ne 1) { throw "Expected exactly one $className.$methodName; got $($nodes.Count)." }
    return $nodes[0]
}
function Get-Field($parsed, [string]$className, [string]$fieldName) {
    $nodes = @($parsed.Root.DescendantNodes() | Where-Object {
        $_ -is [Microsoft.CodeAnalysis.CSharp.Syntax.FieldDeclarationSyntax] -and
        $_.Parent.Identifier.ValueText -eq $className -and
        @($_.Declaration.Variables | Where-Object { $_.Identifier.ValueText -eq $fieldName }).Count -eq 1
    })
    if ($nodes.Count -ne 1) { throw "Expected exactly one $className.$fieldName; got $($nodes.Count)." }
    return $nodes[0]
}
function Save-Extraction($parsed, $node, [string]$name) {
    if ($node.ContainsDiagnostics) { throw "Selected source node has syntax diagnostics: $name" }
    $text = $parsed.Text.Substring($node.Span.Start, $node.Span.Length)
    $path = Join-Path $dest $name
    [IO.File]::WriteAllText($path, $text)
    $span = $parsed.Tree.GetLineSpan($node.Span)
    $extractions.Add([ordered]@{
        SourceSnapshot = $parsed.Path; Extraction = $path; StartOffset = $node.Span.Start; Length = $node.Span.Length
        StartLine = $span.StartLinePosition.Line + 1; EndLine = $span.EndLinePosition.Line + 1
        SHA256 = (Get-FileHash -LiteralPath $path).Hash
        ExactSourceSubstring = ([IO.File]::ReadAllText($path) -ceq $parsed.Text.Substring($node.Span.Start, $node.Span.Length))
    })
    return $text
}
function Verify-NativeMetadata([string]$gamePath, [string]$corePath, [string]$uiPath) {
    $game = [Mono.Cecil.AssemblyDefinition]::ReadAssembly($gamePath)
    $core = [Mono.Cecil.AssemblyDefinition]::ReadAssembly($corePath)
    $ui = [Mono.Cecil.AssemblyDefinition]::ReadAssembly($uiPath)
    try {
        $menuType = $game.MainModule.GetType('Falcon.Game2.Arena2.UI.ArenaMenuUI')
        if (!$menuType -or $menuType.BaseType.FullName -ne 'UnityEngine.MonoBehaviour') { throw 'Native menu hierarchy changed.' }
        $fields = @($menuType.Fields | Where-Object Name -eq Canvas)
        if ($fields.Count -ne 1 -or !$fields[0].IsPrivate -or $fields[0].FieldType.FullName -ne 'UnityEngine.Canvas') { throw 'Native Canvas field changed.' }
        $methods = @($menuType.Methods | Where-Object { $_.Name -eq 'Show' -and $_.Parameters.Count -eq 1 -and $_.Parameters[0].ParameterType.FullName -eq 'System.Boolean' })
        if ($methods.Count -ne 1 -or !$methods[0].IsPublic -or $methods[0].ReturnType.FullName -ne 'System.Void') { throw 'Native Show signature changed.' }
        $show = $methods[0]
        $ops = @($show.Body.Instructions | Where-Object { $_.OpCode.Name -ne 'nop' })
        if (($ops.OpCode.Name -join ',') -ne 'ldarg.0,ldfld,callvirt,ldarg.1,callvirt,ret' -or
            $ops[1].Operand.FullName -ne 'UnityEngine.Canvas Falcon.Game2.Arena2.UI.ArenaMenuUI::Canvas' -or
            $ops[2].Operand.FullName -ne 'UnityEngine.GameObject UnityEngine.Component::get_gameObject()' -or
            $ops[4].Operand.FullName -ne 'System.Void UnityEngine.GameObject::SetActive(System.Boolean)' -or
            $show.Body.ExceptionHandlers.Count -ne 0) { throw 'Native Show IL no longer matches the archived one-statement method.' }
        $hierarchy = [ordered]@{
            'UnityEngine.MonoBehaviour' = 'UnityEngine.Behaviour'
            'UnityEngine.Behaviour' = 'UnityEngine.Component'
            'UnityEngine.Component' = 'UnityEngine.Object'
            'UnityEngine.GameObject' = 'UnityEngine.Object'
        }
        foreach ($name in $hierarchy.Keys) {
            if ($core.MainModule.GetType($name).BaseType.FullName -ne $hierarchy[$name]) { throw "Native hierarchy changed: $name" }
        }
        if ($ui.MainModule.GetType('UnityEngine.Canvas').BaseType.FullName -ne 'UnityEngine.Behaviour') { throw 'Native Canvas hierarchy changed.' }
        $unityObject = $core.MainModule.GetType('UnityEngine.Object')
        foreach ($name in 'op_Equality', 'op_Inequality') {
            $operators = @($unityObject.Methods | Where-Object { $_.Name -eq $name -and $_.IsStatic -and $_.Parameters.Count -eq 2 })
            if ($operators.Count -ne 1) { throw "Unity null operator missing: $name" }
        }
        $comparison = @($unityObject.Methods | Where-Object Name -eq CompareBaseObjects)
        if ($comparison.Count -ne 1) { throw 'Unity CompareBaseObjects missing.' }
        return [ordered]@{
            ReadMethod = 'Mono.Cecil.AssemblyDefinition.ReadAssembly only; native assemblies are data, never CLR-loaded or executed.'
            Verified = $true; ArenaMenuBase = $menuType.BaseType.FullName; CanvasField = $fields[0].FullName
            CanvasFieldAttributes = $fields[0].Attributes.ToString(); ShowSignature = $show.FullName
            ShowIL = @($show.Body.Instructions | ForEach-Object ToString)
            CoreHierarchy = $hierarchy; CanvasBase = $ui.MainModule.GetType('UnityEngine.Canvas').BaseType.FullName
            CompareBaseObjectsIL = @($comparison[0].Body.Instructions | ForEach-Object ToString)
            Note = 'Metadata establishes the native call shape and type hierarchy. Fixture Destroyed flags and injected exceptions are substitutes for native object liveness.'
        }
    } finally { $game.Dispose(); $core.Dispose(); $ui.Dispose() }
}

try {
    # PowerShell carries Roslyn 5.x. Never load the newer SDK Roslyn into pwsh;
    # use the already-compatible assembly for syntax only, and dotnet csc out of process.
    Add-Type -AssemblyName Microsoft.CodeAnalysis.CSharp
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $branch = (& git -C $repo branch --show-current).Trim()
    if ($LASTEXITCODE -ne 0 -or $branch -ne 'main') { throw "Expected active main checkout, got $branch" }
    & git -C $repo status --short --branch | Set-Content -LiteralPath (Join-Path $dest 'git-status.txt')
    $head = (& git -C $repo rev-parse HEAD).Trim()
    $null = Snapshot-File (Join-Path $repo 'AGENTS.md') 'AGENTS.md.source.txt'
    $current = Parse-Source (Snapshot-File (Join-Path $repo 'src/UI/MapMenuUI.cs') 'current-MapMenuUI.cs.source.txt')
    $caller = Parse-Source (Snapshot-File (Join-Path $repo 'src/Game/CampaignPvEManager.cs') 'current-CampaignPvEManager.cs.source.txt')
    $native = Parse-Source (Snapshot-File $NativeSourcePath 'native-ArenaMenuUI.cs.source.txt') -AllowArchivedToolNotice
    $fixturePath = Snapshot-File (Join-Path $PSScriptRoot 'ArenaMenuTeardownFixture.cs') 'ArenaMenuTeardownFixture.cs'
    $null = Snapshot-File $PSCommandPath 'ArenaMenuTeardownFixture.ps1'
    $archiveHash = (Get-FileHash -LiteralPath $BeforeArchivePath).Hash
    $zip = [IO.Compression.ZipFile]::OpenRead([IO.Path]::GetFullPath($BeforeArchivePath))
    try {
        $historical = Parse-Source (Snapshot-Entry $zip 'src/Game/CampaignPvEManager.cs' 'historical-CampaignPvEManager.cs.source.txt')
        $historicalMap = Parse-Source (Snapshot-Entry $zip 'src/UI/MapMenuUI.cs' 'historical-MapMenuUI.cs.source.txt')
    } finally { $zip.Dispose() }
    if ((Get-FileHash -LiteralPath $BeforeArchivePath).Hash -ne $archiveHash) { throw 'Historical ZIP changed during extraction.' }
    $manifest.Add([ordered]@{ Source = $BeforeArchivePath; Snapshot = 'Selected entries retained; archive itself read-only'; SHA256 = $archiveHash })

    $helper = Save-Extraction $current (Get-Method $current 'MapMenuUI' 'HideForTeardown') 'extracted-HideForTeardown.cs.txt'
    $cache = Save-Extraction $current (Get-Field $current 'MapMenuUI' 'MenuCanvasField') 'extracted-MenuCanvasField.cs.txt'
    $nativeShowNode = Get-Method $native 'ArenaMenuUI' 'Show'
    if ($nativeShowNode.Body.Statements.Count -ne 1 -or $nativeShowNode.Body.Statements[0].ToString() -cne 'Canvas.gameObject.SetActive(show);') {
        throw 'Archived native Show changed; review the boundary before continuing.'
    }
    $nativeShow = Save-Extraction $native $nativeShowNode 'extracted-native-Show.cs.txt'
    $nativeField = Save-Extraction $native (Get-Field $native 'ArenaMenuUI' 'Canvas') 'extracted-native-Canvas.cs.txt'
    $beforeTeardown = Get-Method $historical 'CampaignPvEManager' 'TeardownRuntimeOnly'
    $null = Save-Extraction $historical $beforeTeardown 'historical-TeardownRuntimeOnly.cs.txt'
    $null = Save-Extraction $caller (Get-Method $caller 'CampaignPvEManager' 'TeardownRuntimeOnly') 'current-TeardownRuntimeOnly.cs.txt'
    $historicalIfs = @($beforeTeardown.DescendantNodes() | Where-Object {
        $_ -is [Microsoft.CodeAnalysis.CSharp.Syntax.IfStatementSyntax] -and
        $_.Condition.ToString() -ceq 'arenaGame.MenuUI != null' -and $_.Statement.ToString() -ceq 'arenaGame.MenuUI.Show(false);'
    })
    if ($historicalIfs.Count -ne 1) { throw 'Historical guarded native call site missing/ambiguous.' }
    $beforeGuard = Save-Extraction $historical $historicalIfs[0] 'extracted-historical-menu-guard.cs.txt'
    $historicalCache = Save-Extraction $historicalMap (Get-Field $historicalMap 'MapMenuUI' 'MenuCanvasField') 'extracted-historical-MenuCanvasField.cs.txt'
    if ($historicalCache -cne $cache) { throw 'Current cached Canvas field differs from the historical declaration; review required.' }

    $generated = @"
using System;
using System.Reflection;
using Falcon.Game2.Arena2.UI;
using HarmonyLib;
using UnityEngine;
namespace TCAMultiplayer.UI {
    internal static class MapMenuUI {
$cache
$helper
    }
}
namespace Falcon.Game2.Arena2.UI {
    public class ArenaMenuUI : MonoBehaviour {
$nativeField
$nativeShow
    }
}
internal static class HistoricalCallSite {
    internal static void Hide(ArenaMenuUI menu) {
        var arenaGame = new ArenaBoundary { MenuUI = menu };
$beforeGuard
    }
}
"@
    $generatedPath = Join-Path $dest 'ExtractedArenaMenu.cs'
    [IO.File]::WriteAllText($generatedPath, $generated)
    # Re-parse the compilation unit and prove all inserted native/production nodes
    # remain byte-for-byte text-equal to the source substrings (no rewrites).
    $compiled = Parse-Source $generatedPath
    foreach ($pair in @(
        @((Get-Method $compiled 'MapMenuUI' 'HideForTeardown'), $helper),
        @((Get-Field $compiled 'MapMenuUI' 'MenuCanvasField'), $cache),
        @((Get-Method $compiled 'ArenaMenuUI' 'Show'), $nativeShow),
        @((Get-Field $compiled 'ArenaMenuUI' 'Canvas'), $nativeField)
    )) {
        if ($compiled.Text.Substring($pair[0].Span.Start, $pair[0].Span.Length) -cne $pair[1]) { throw 'Generated member changed during insertion.' }
    }
    Save-Json 'extractions.json' @($extractions)
    Save-Json 'scope.json' ([ordered]@{
        Branch = $branch; Head = $head
        Production = 'Exact MapMenuUI.HideForTeardown and cached MenuCanvasField declaration; no other MapMenuUI members execute.'
        Native = 'Exact archived ArenaMenuUI.Show(bool) and serialized private Canvas field; remaining native class is replaced by explicit inert boundaries.'
        DirectBefore = 'Unconditional menu.Show(false), intentionally bypasses historical menu guard. Null/destroyed menu failures here are boundary characterization, not newly fixed historical caller defects.'
        HistoricalBefore = 'Exact candidate-08 if (arenaGame.MenuUI != null) arenaGame.MenuUI.Show(false) statement, with an inert arenaGame receiver. Historical caller already skipped null/destroyed menus.'
        CallerBounds = 'Both entire current and historical CampaignPvEManager files and TeardownRuntimeOnly methods retained as evidence only. No outer guard, state-reset sequence, catch-and-log behavior, Finish, disposal, event cleanup, or whole caller is executed.'
        Observability = 'Unchanged native Show has one Canvas.gameObject getter and one SetActive. Counts at those boundaries observe body entry and completed Show(false); Show itself is not instrumented.'
        UnityBoundary = 'CLR-null and independent retained/destroyed Object wrappers for menu, Canvas and GameObject; overloaded ==, != and bool; getter and SetActive counters/errors. CLR reflection FieldInfo.GetValue is real; Harmony AccessTools.Field lookup is a minimal stub.'
        SyntheticFaults = 'A live Canvas with null/destroyed GameObject, independent liveness transitions and injected sentinel exceptions are error-contract tests, not verified reachable native lifecycle states. Destroyed Canvas getter throws a fixture NullReferenceException.'
        MissingMetadata = 'Separate process makes the AccessTools lookup return null. Checks MissingFieldException escapes for live menus and Unity-null menus still skip.'
        Excluded = 'No game launch, Unity runtime execution, Harmony patch installation, entire caller coverage, native scene/navigation flow, shared build/test, csproj restore, project bin/obj writes, network, Steam, Internet or performance claims.'
    })

    $managed = Join-Path $repo 'TinyCombatArena[Host]/Arena_Data/Managed'
    $gamePath = Snapshot-File (Join-Path $managed 'Assembly-CSharp.dll') 'native-Assembly-CSharp.dll'
    $corePath = Snapshot-File (Join-Path $managed 'UnityEngine.CoreModule.dll') 'native-UnityEngine.CoreModule.dll'
    $uiPath = Snapshot-File (Join-Path $managed 'UnityEngine.UIModule.dll') 'native-UnityEngine.UIModule.dll'
    if ((Get-FileHash -LiteralPath $gamePath).Hash -ne '5DA3CCAAF1E10502EED0812A20BBE255B2C8B2566672D79193661441A80D9D8B') { throw 'Unexpected native Assembly-CSharp build.' }
    if ((Get-FileHash -LiteralPath $corePath).Hash -ne 'E44B24A0F2C4C0545EE21B1DA7197BB8F7E791F4C00F454538EFD90E49409E62') { throw 'Unexpected native CoreModule build.' }
    $cecilPath = Snapshot-File (Join-Path $repo 'libs/Mono.Cecil.dll') 'Mono.Cecil.dll'
    Add-Type -Path $cecilPath
    Save-Json 'native-metadata.json' (Verify-NativeMetadata $gamePath $corePath $uiPath)

    $dotnet = (Get-Command dotnet -CommandType Application).Source
    $sdk = Get-ChildItem -LiteralPath (Join-Path (Split-Path $dotnet) 'sdk') -Directory |
        Where-Object { Test-Path -LiteralPath (Join-Path $_.FullName 'Roslyn/bincore/csc.dll') } |
        Sort-Object { [version]($_.Name -split '-')[0] } -Descending | Select-Object -First 1
    if (!$sdk) { throw 'A local SDK Roslyn compiler is required.' }
    $refs = Join-Path $env:USERPROFILE '.nuget/packages/microsoft.netframework.referenceassemblies.net472/1.0.3/build/.NETFramework/v4.7.2'
    $csc = Join-Path $sdk.FullName 'Roslyn/bincore/csc.dll'
    $exe = Join-Path $dest 'ArenaMenuTeardownFixture.exe'
    $referencePaths = @('mscorlib', 'System', 'System.Core' | ForEach-Object { Join-Path $refs ($_.ToString() + '.dll') })
    $compiler = @($csc, '/nologo', '/noconfig', '/nostdlib+', '/langversion:latest', '/deterministic+',
        '/define:ARENA_MENU_TEARDOWN_FIXTURE', '/target:exe', "/out:$exe")
    $compiler += @($referencePaths | ForEach-Object { "/reference:$_" })
    $compiler += @($fixturePath, $generatedPath)
    $runtime = (& $dotnet --list-runtimes | Where-Object { $_ -like 'Microsoft.NETCore.App *' } | Select-Object -Last 1) -split ' '
    Save-Json 'ArenaMenuTeardownFixture.runtimeconfig.json' @{ runtimeOptions = @{ framework = @{ name = 'Microsoft.NETCore.App'; version = $runtime[1] } } }
    $toolPaths = @($dotnet, (Get-Command pwsh -CommandType Application).Source, $csc,
        (Join-Path $sdk.FullName 'Roslyn/bincore/Microsoft.CodeAnalysis.dll'),
        (Join-Path $sdk.FullName 'Roslyn/bincore/Microsoft.CodeAnalysis.CSharp.dll'),
        [Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree].Assembly.Location, [Mono.Cecil.AssemblyDefinition].Assembly.Location) + $referencePaths
    Save-Json 'toolchain.json' ([ordered]@{
        PowerShell = $PSVersionTable.PSVersion.ToString(); Dotnet = $dotnet; SDK = $sdk.Name; Runtime = $runtime[1]
        SyntaxParser = [Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree].Assembly.FullName
        Cecil = [Mono.Cecil.AssemblyDefinition].Assembly.FullName
        CompilerArguments = $compiler; WorkingDirectory = $dest
        ToolHashes = @($toolPaths | Select-Object -Unique | ForEach-Object { Get-FileHash -LiteralPath $_ | Select-Object Path, Hash })
    })
    Save-Json 'source-hashes.json' @($manifest)
    Push-Location -LiteralPath $dest
    try {
        & $dotnet @compiler 2>&1 | Tee-Object -FilePath (Join-Path $dest 'compile.log')
        if ($LASTEXITCODE -ne 0) { throw "Fixture compilation failed: $LASTEXITCODE" }
        foreach ($mode in 'before-direct-native', 'before-historical-guard', 'after-current-helper', 'after-missing-metadata') {
            $logPath = Join-Path $dest ($mode + '.log')
            & $dotnet $exe $mode 2>&1 | Tee-Object -FilePath $logPath
            $exitCode = $LASTEXITCODE
            $summary = @(Select-String -LiteralPath $logPath -Pattern '^TOTAL mode=(\S+) passed=(\d+) failed=(\d+) assertions=(\d+)$')
            if ($summary.Count -ne 1) { throw "Missing summary for $mode; exit=$exitCode" }
            $groups = $summary[0].Matches[0].Groups
            $failedCases = @(Select-String -LiteralPath $logPath -Pattern '^FAIL ([^ ]+) \|' | ForEach-Object { $_.Matches[0].Groups[1].Value })
            $runs.Add([ordered]@{ Mode = $mode; ExitCode = $exitCode; Passed = [int]$groups[2].Value; Failed = [int]$groups[3].Value; Assertions = [int]$groups[4].Value; FailedCases = $failedCases; Log = $logPath })
        }
        # Also compile the fixture file with NO symbol, in isolation, to prove
        # shared wildcard test compilation sees no stubs or fixture types.
        $withoutSymbol = @($csc, '/nologo', '/noconfig', '/nostdlib+', '/target:library', '/deterministic+', "/out:$dest/FixtureSymbolDisabled.dll")
        $withoutSymbol += @($referencePaths | ForEach-Object { "/reference:$_" })
        $withoutSymbol += $fixturePath
        & $dotnet @withoutSymbol 2>&1 | Tee-Object -FilePath (Join-Path $dest 'symbol-disabled-compile.log')
        if ($LASTEXITCODE -ne 0) { throw 'Symbol-disabled fixture compilation failed.' }
        $disabled = [Mono.Cecil.AssemblyDefinition]::ReadAssembly((Join-Path $dest 'FixtureSymbolDisabled.dll'))
        try {
            $types = @($disabled.MainModule.Types | Where-Object Name -ne '<Module>')
            Save-Json 'symbol-isolation.json' @{ Verified = ($types.Count -eq 0); DefinedTypes = @($types | ForEach-Object FullName); CompilerArguments = $withoutSymbol }
            if ($types.Count) { throw 'Fixture leaked types without its explicit symbol.' }
        } finally { $disabled.Dispose() }
    } finally { Pop-Location }

    $expectedDirect = @('clr-null-menu-skips', 'destroyed-menu-live-canvas-skips', 'live-menu-clr-null-canvas-skips',
        'live-menu-destroyed-canvas-skips', 'destroyed-menu-destroyed-canvas-skips', 'canvas-destruction-between-teardowns-skips-second')
    $expectedHistorical = @('live-menu-clr-null-canvas-skips', 'live-menu-destroyed-canvas-skips', 'canvas-destruction-between-teardowns-skips-second')
    foreach ($baseline in @(@($runs[0], $expectedDirect), @($runs[1], $expectedHistorical))) {
        if ($baseline[0].ExitCode -ne 1 -or ($baseline[0].Passed + $baseline[0].Failed) -ne 15 -or
            $baseline[0].Failed -ne $baseline[1].Count -or
            (@($baseline[0].FailedCases | Sort-Object) -join '|') -cne (@($baseline[1] | Sort-Object) -join '|')) {
            throw "Baseline failures differed from the exact expected set: $($baseline[0].Mode)"
        }
    }
    if ($runs[2].ExitCode -ne 0 -or $runs[2].Passed -ne 15 -or $runs[2].Failed -ne 0 -or
        $runs[3].ExitCode -ne 0 -or $runs[3].Passed -ne 4 -or $runs[3].Failed -ne 0) { throw 'Current helper assertions failed.' }
    if ($runs[0].Assertions -ne $runs[1].Assertions -or $runs[0].Assertions -ne $runs[2].Assertions) { throw 'Common before/after assertion counts differed.' }
    $result.Succeeded = $true
    $result['ExecutableSHA256'] = (Get-FileHash -LiteralPath $exe).Hash
    $result['ExpectedBaselineFailuresRetained'] = $true
} catch {
    $result.Error = $_.ToString()
    [IO.File]::WriteAllText((Join-Path $dest 'runner-error.txt'), ($_ | Out-String))
    Write-Warning $result.Error
} finally {
    $result.Modes = @($runs)
    Save-Json 'source-hashes.json' @($manifest)
    Save-Json 'extractions.json' @($extractions)
    Save-Json 'result.json' $result
    Save-Json 'artifact-hashes.json' @(Get-ChildItem -LiteralPath $dest -File | Where-Object Name -ne 'artifact-hashes.json' |
        ForEach-Object { Get-FileHash -LiteralPath $_.FullName | Select-Object Path, Hash })
    Write-Output "Evidence=$dest"
}
if (!$result.Succeeded) { exit 1 }
exit 0
