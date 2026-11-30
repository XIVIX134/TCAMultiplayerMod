Set-StrictMode -Version Latest

function New-TcampReleaseSourceSnapshot {
    param([Parameter(Mandatory)][string]$Tree, [Parameter(Mandatory)][string]$Root)

    # A separate index pins checkout-index to the tree being released, even when
    # the working copy contains partial staging, ignored sources or old outputs.
    $container = Join-Path ([IO.Path]::GetTempPath()) ("tcamp-release-source-" + [Guid]::NewGuid().ToString('N'))
    $source = Join-Path $container 'source'
    New-Item -ItemType Directory -Path $source | Out-Null
    $snapshot = [pscustomobject]@{ Container = $container; Root = $source; Tree = $Tree }
    try {
        $entries = @(& git ls-tree -r $Tree)
        if ($LASTEXITCODE -ne 0) { throw 'Could not inspect the release source tree.' }
        if (@($entries | Where-Object { $_ -notmatch '^100(644|755) blob ' }).Count) {
            throw 'Release source snapshots require regular files; linked files and submodules are unsupported.'
        }
        $previousIndex = $env:GIT_INDEX_FILE
        $previousWorkTree = $env:GIT_WORK_TREE
        try {
            $env:GIT_INDEX_FILE = Join-Path $container 'index'
            # Attribute lookup must also use the snapshot/index, rather than an
            # unstaged .gitattributes file in the developer's working copy.
            $env:GIT_WORK_TREE = $source
            Invoke-TcampCheckedCommand 'git' @('read-tree', $Tree)
            Invoke-TcampCheckedCommand 'git' @('checkout-index', '--all', '--force', '--ignore-skip-worktree-bits', "--prefix=$($source.Replace('\', '/'))/")
        }
        finally { $env:GIT_INDEX_FILE = $previousIndex; $env:GIT_WORK_TREE = $previousWorkTree }

        # Local third-party reference DLLs are deliberately not source-controlled.
        # Copy only those dependencies; never copy working source or build outputs.
        $references = Join-Path $source 'libs'
        New-Item -ItemType Directory -Path $references -Force | Out-Null
        Get-ChildItem -LiteralPath (Join-Path $Root 'libs') -Filter '*.dll' -File |
            ForEach-Object { Copy-Item -LiteralPath $_.FullName -Destination $references }
        return $snapshot
    }
    catch {
        Remove-TcampReleaseSourceSnapshot $snapshot
        throw
    }
}

function Remove-TcampReleaseSourceSnapshot {
    param([Parameter(Mandatory)]$Snapshot)
    $container = [IO.Path]::GetFullPath($Snapshot.Container)
    $parent = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd([IO.Path]::DirectorySeparatorChar)
    if ([IO.Path]::GetDirectoryName($container) -cne $parent -or
        [IO.Path]::GetFileName($container) -cnotmatch '^tcamp-release-source-[0-9a-f]{32}$' -or
        [IO.Path]::GetFullPath($Snapshot.Root) -cne (Join-Path $container 'source')) {
        throw 'Refusing to delete an unowned release source snapshot.'
    }
    if (Test-Path -LiteralPath $container) { Remove-Item -LiteralPath $container -Recurse -Force }
}
