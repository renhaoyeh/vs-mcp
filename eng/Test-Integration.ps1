param(
    [string]$RootSuffix = 'VsMcpTests',
    [string]$Filter = 'FullyQualifiedName~ServerTests|FullyQualifiedName~BridgeMultiInstanceTests',
    [switch]$TestBundledVsix,
    [string]$VsInstanceId
)
$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path $PSScriptRoot -Parent
Set-Location $projectRoot
$setup = Join-Path $projectRoot 'artifacts/bridge/VsMcp.Setup.exe'
if (-not (Test-Path -LiteralPath $setup)) { throw 'Build VS MCP Setup first.' }
$testRoot = Join-Path ([IO.Path]::GetTempPath()) ('vs-mcp-release-test-' + [guid]::NewGuid().ToString('N'))
$previousBridgeRoot = $env:VS_MCP_TEST_BRIDGE_ROOT
$previousSuffix = $env:VS_MCP_TEST_ROOT_SUFFIX
$previousVsRoot = $env:VS_MCP_VS_ROOT
$previousSkipInstall = $env:VS_MCP_SKIP_INSTALL
try {
    $arguments = @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/SP-', '/NORESTART', '/TestInstall=1', "/DIR=`"$testRoot`"")
    if ($TestBundledVsix) {
        $vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio/Installer/vswhere.exe'
        $instances = & $vswhere -products '*' -prerelease -version '[18.0,19.0)' -requires Microsoft.VisualStudio.Component.CoreEditor -format json
        if ($LASTEXITCODE -ne 0) { throw 'Could not discover the Visual Studio installation for the bundled test.' }
        $targets = @((($instances -join "`n") | ConvertFrom-Json) | Where-Object {
            (!$VsInstanceId -or $_.instanceId -eq $VsInstanceId) -and
            (Test-Path -LiteralPath (Join-Path $_.installationPath 'Common7/IDE/VSIXInstaller.exe'))
        })
        if ($targets.Count -ne 1) { throw 'Specify -VsInstanceId to select exactly one compatible Visual Studio installation.' }
        $target = $targets[0]
        $arguments += "/VsixTestRootSuffix=$RootSuffix"
        $arguments += "/VsInstanceId=$($target.instanceId)"
        $env:VS_MCP_VS_ROOT = $target.installationPath
        $env:VS_MCP_SKIP_INSTALL = '1'
    }
    $installation = Start-Process -FilePath $setup -ArgumentList ($arguments + "/LOG=`"$testRoot.log`"") -WindowStyle Hidden -PassThru -Wait
    if ($installation.ExitCode -ne 0) { throw "Isolated Setup failed ($($installation.ExitCode)); see $testRoot.log" }
    if ($TestBundledVsix) {
        $replaceLog = "$testRoot-replace.log"
        $replacement = Start-Process -FilePath $setup -ArgumentList ($arguments + @('/ReplaceVsix=1', "/LOG=`"$replaceLog`"")) -WindowStyle Hidden -PassThru -Wait
        if ($replacement.ExitCode -ne 0) { throw "Same-version replacement failed ($($replacement.ExitCode)); see $replaceLog" }
        foreach ($action in 'uninstall', 'install') {
            $nativeStep = "VSIX Installer exited with code 0. Log: $testRoot\vsix-$action.log"
            if (-not (Select-String -LiteralPath $replaceLog -SimpleMatch $nativeStep -Quiet)) {
                throw "Replacement did not verify native VSIX $action success; see $replaceLog"
            }
        }
        Write-Output "Native VSIX install and same-version uninstall/install passed in $RootSuffix."
    }
    $env:VS_MCP_TEST_BRIDGE_ROOT = $testRoot
    $env:VS_MCP_TEST_ROOT_SUFFIX = $RootSuffix
    & dotnet test tests/VsMcp.IntegrationTests -c Release --filter $Filter --logger 'console;verbosity=normal'
    if ($LASTEXITCODE -ne 0) { throw 'Experimental-hive integration tests failed.' }
} finally {
    $env:VS_MCP_TEST_BRIDGE_ROOT = $previousBridgeRoot
    $env:VS_MCP_TEST_ROOT_SUFFIX = $previousSuffix
    $env:VS_MCP_VS_ROOT = $previousVsRoot
    $env:VS_MCP_SKIP_INSTALL = $previousSkipInstall
    # Resolve and verify the exact owned temporary root before recursive cleanup.
    $resolvedTestRoot = [IO.Path]::GetFullPath($testRoot)
    $expectedParent = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\')
    if ((Split-Path $resolvedTestRoot -Parent) -ne $expectedParent -or (Split-Path $resolvedTestRoot -Leaf) -notlike 'vs-mcp-release-test-*') {
        throw "Refusing cleanup outside the owned test root: $resolvedTestRoot"
    }
    if (Test-Path -LiteralPath $resolvedTestRoot) { Remove-Item -LiteralPath $resolvedTestRoot -Recurse -Force }
}
