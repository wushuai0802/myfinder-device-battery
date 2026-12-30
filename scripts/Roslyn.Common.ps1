$script:DeviceBatteryHandleRules = 'MFH0001,MFH0002,MFH0003,MFH0004,MFH0005,MFH0006'

function Find-DeviceBatteryVsRoslynDir {
    $candidates = @()
    if (${env:ProgramFiles(x86)}) {
        $candidates += (Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe')
    }
    if ($env:ProgramFiles) {
        $candidates += (Join-Path $env:ProgramFiles 'Microsoft Visual Studio\Installer\vswhere.exe')
    }
    foreach ($vswhere in $candidates) {
        if (-not (Test-Path -LiteralPath $vswhere -PathType Leaf)) { continue }
        $installPath = & $vswhere -latest -products * -requires Microsoft.Component.MSBuild -property installationPath 2>$null | Select-Object -First 1
        if ([string]::IsNullOrWhiteSpace($installPath)) { continue }
        $roslynDir = Join-Path $installPath 'MSBuild\Current\Bin\Roslyn'
        $required = @('csc.exe', 'Microsoft.CodeAnalysis.dll', 'Microsoft.CodeAnalysis.CSharp.dll', 'System.Collections.Immutable.dll', 'System.Memory.dll')
        $allPresent = $true
        foreach ($name in $required) {
            if (-not (Test-Path -LiteralPath (Join-Path $roslynDir $name) -PathType Leaf)) {
                $allPresent = $false
                break
            }
        }
        if ($allPresent) { return $roslynDir }
    }
    return $null
}

function Find-DeviceBatteryDotnetSdk {
    $cmd = Get-Command dotnet -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
    if (-not $cmd) { return $null }
    $sdkLines = & $cmd.Source --list-sdks 2>$null
    if ($LASTEXITCODE -ne 0 -or -not $sdkLines) { return $null }
    foreach ($line in @($sdkLines)) {
        if ($line -match '^(\d+)\.(\d+)\.') {
            if ([int]$Matches[1] -ge 8) {
                return $cmd.Source
            }
        }
    }
    return $null
}

function Resolve-DeviceBatteryRoslynToolchain {
    param(
        [ValidateSet('auto', 'sdk', 'roslyn', 'legacy')][string]$BuildEngine = 'auto',
        [switch]$RequireRoslyn
    )
    $frameworkDir = Join-Path $env:SystemRoot 'Microsoft.NET\Framework64\v4.0.30319'
    $legacyCsc = Join-Path $frameworkDir 'csc.exe'
    $roslynDir = Find-DeviceBatteryVsRoslynDir
    $dotnetPath = Find-DeviceBatteryDotnetSdk

    $selected = $BuildEngine
    if ($selected -eq 'auto') {
        if ($dotnetPath) {
            $selected = 'sdk'
        } elseif ($roslynDir) {
            $selected = 'roslyn'
        } elseif ($RequireRoslyn) {
            throw 'Roslyn toolchain is required (-RequireRoslyn), but neither .NET SDK >= 8.0 nor VS BuildTools Roslyn was found.'
        } else {
            $selected = 'legacy'
        }
    }

    if ($selected -eq 'sdk') {
        if (-not $dotnetPath) {
            throw 'BuildEngine "sdk" requires .NET SDK >= 8.0 on PATH.'
        }
        $compiler = if ($roslynDir) { Join-Path $roslynDir 'csc.exe' } else { $legacyCsc }
        return [pscustomobject]@{
            Engine       = 'sdk'
            Dotnet       = $dotnetPath
            RoslynDir    = $roslynDir
            Compiler     = $compiler
            FrameworkDir = $frameworkDir
        }
    }

    if ($selected -eq 'roslyn') {
        if (-not $roslynDir) {
            throw 'BuildEngine "roslyn" requires Visual Studio / Build Tools MSBuild Roslyn discovered via vswhere.exe.'
        }
        return [pscustomobject]@{
            Engine       = 'roslyn'
            Dotnet       = $dotnetPath
            RoslynDir    = $roslynDir
            Compiler     = (Join-Path $roslynDir 'csc.exe')
            FrameworkDir = $frameworkDir
        }
    }

    if ($RequireRoslyn) {
        throw 'BuildEngine "legacy" cannot satisfy -RequireRoslyn.'
    }
    if (-not (Test-Path -LiteralPath $legacyCsc -PathType Leaf)) {
        throw 'Windows .NET Framework 4.x csc.exe is unavailable.'
    }
    return [pscustomobject]@{
        Engine       = 'legacy'
        Dotnet       = $dotnetPath
        RoslynDir    = $roslynDir
        Compiler     = $legacyCsc
        FrameworkDir = $frameworkDir
    }
}

function Build-DeviceBatteryHandleAnalyzer {
    param(
        [Parameter(Mandatory)][string]$ProjectRoot,
        [Parameter(Mandatory)][pscustomobject]$Toolchain,
        [Parameter(Mandatory)][string]$OutputDirectory
    )
    New-Item -ItemType Directory -Path $OutputDirectory -Force | Out-Null
    $analyzerSrc = Join-Path $ProjectRoot 'tools\HandleLeakAnalyzer\HandleLeakAnalyzer.cs'
    if (-not (Test-Path -LiteralPath $analyzerSrc -PathType Leaf)) {
        throw ('Missing handle leak analyzer source: ' + $analyzerSrc)
    }
    $analyzerDll = Join-Path $OutputDirectory 'MyFinder.HandleLeakAnalyzer.dll'
    if ($Toolchain.RoslynDir) {
        $csc = Join-Path $Toolchain.RoslynDir 'csc.exe'
        $netstandard = Join-Path $Toolchain.FrameworkDir 'netstandard.dll'
        if (-not (Test-Path -LiteralPath $netstandard -PathType Leaf)) {
            throw ('Missing netstandard facade assembly: ' + $netstandard)
        }
        $compileOutput = & $csc /nologo /target:library /langversion:7.3 /deterministic /nowarn:1701,1702 `
            ("/r:" + $netstandard) `
            ("/r:" + (Join-Path $Toolchain.RoslynDir 'Microsoft.CodeAnalysis.dll')) `
            ("/r:" + (Join-Path $Toolchain.RoslynDir 'Microsoft.CodeAnalysis.CSharp.dll')) `
            ("/r:" + (Join-Path $Toolchain.RoslynDir 'System.Collections.Immutable.dll')) `
            ("/r:" + (Join-Path $Toolchain.RoslynDir 'System.Memory.dll')) `
            ("/out:" + $analyzerDll) `
            $analyzerSrc 2>&1
        if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $analyzerDll -PathType Leaf)) {
            if ($compileOutput) { Write-Host ($compileOutput | Out-String) }
            throw 'MyFinder.HandleLeakAnalyzer compilation failed.'
        }
        return [string]$analyzerDll
    }

    if ($Toolchain.Engine -eq 'sdk' -and $Toolchain.Dotnet) {
        $proj = Join-Path $ProjectRoot 'tools\HandleLeakAnalyzer\MyFinder.HandleLeakAnalyzer.csproj'
        $objDir = (Join-Path $OutputDirectory 'analyzer-obj').TrimEnd('\', '/') + '\'
        $outDir = $OutputDirectory.TrimEnd('\', '/') + '\'
        $emptySrc = Join-Path $OutputDirectory 'empty-nuget-analyzer'
        New-Item -ItemType Directory -Path $emptySrc -Force | Out-Null
        $sdkOutput = & $Toolchain.Dotnet build $proj -c Release -nologo --source $emptySrc ("-p:OutDir=" + $outDir) ("-p:BaseIntermediateOutputPath=" + $objDir) 2>&1
        if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $analyzerDll -PathType Leaf)) {
            if ($sdkOutput) { Write-Host ($sdkOutput | Out-String) }
            throw 'MyFinder.HandleLeakAnalyzer SDK compilation failed.'
        }
        return [string]$analyzerDll
    }

    throw 'Cannot compile MyFinder.HandleLeakAnalyzer without MSBuild Roslyn or .NET SDK.'
}

function Invoke-DeviceBatteryRoslynBuild {
    param(
        [Parameter(Mandatory)][pscustomobject]$Toolchain,
        [string]$ProjectPath,
        [string]$OutputDirectory,
        [string]$IntermediateDirectory,
        [string]$AnalyzerPath,
        [string]$AssemblyInfoPath,
        [string[]]$CscArgs,
        [string]$TargetLabel = 'project'
    )
    if ($Toolchain.Engine -eq 'sdk') {
        if ([string]::IsNullOrWhiteSpace($ProjectPath) -or -not (Test-Path -LiteralPath $ProjectPath -PathType Leaf)) {
            throw ('Missing SDK project file for ' + $TargetLabel + ': ' + $ProjectPath)
        }
        New-Item -ItemType Directory -Path $OutputDirectory, $IntermediateDirectory -Force | Out-Null
        $emptyNuget = Join-Path $IntermediateDirectory 'empty-nuget'
        New-Item -ItemType Directory -Path $emptyNuget -Force | Out-Null
        $outDirArg = $OutputDirectory.TrimEnd('\', '/') + '\'
        $objDirArg = $IntermediateDirectory.TrimEnd('\', '/') + '\'
        $dotnetArgs = @(
            'build', $ProjectPath,
            '-c', 'Release',
            '-nologo',
            '--source', $emptyNuget,
            ('-p:OutDir=' + $outDirArg),
            ('-p:BaseIntermediateOutputPath=' + $objDirArg)
        )
        if ($AnalyzerPath) {
            $dotnetArgs += ('-p:HandleLeakAnalyzerDll=' + $AnalyzerPath)
        }
        if ($AssemblyInfoPath) {
            $dotnetArgs += ('-p:GeneratedAssemblyInfoFile=' + $AssemblyInfoPath)
        }
        & $Toolchain.Dotnet @dotnetArgs
        if ($LASTEXITCODE -ne 0) {
            throw ($TargetLabel + ' SDK build failed.')
        }
        return
    }

    $argsList = New-Object 'System.Collections.Generic.List[string]'
    $argsList.Add('/nologo')
    if ($Toolchain.Engine -eq 'roslyn') {
        $argsList.Add('/deterministic')
        $hasLangVersion = $false
        foreach ($arg in @($CscArgs)) {
            if ($arg -match '^/langversion:') { $hasLangVersion = $true; break }
        }
        if (-not $hasLangVersion) {
            $argsList.Add('/langversion:7.3')
        }
        if ($AnalyzerPath) {
            $argsList.Add('/analyzer:' + $AnalyzerPath)
            $argsList.Add('/warnaserror:' + $script:DeviceBatteryHandleRules)
        }
    }
    foreach ($arg in @($CscArgs)) {
        if ($null -ne $arg -and $arg -ne '') {
            $argsList.Add($arg)
        }
    }
    & $Toolchain.Compiler @argsList
    if ($LASTEXITCODE -ne 0) {
        throw ($TargetLabel + ' build failed (' + $Toolchain.Engine + ').')
    }
}
