# Builds 사운드 밸런서 with the C# compiler that ships with Windows (.NET Framework 4.8). Nothing to install.
#   .\build.ps1          -> dist\사운드 밸런서 v<version>.exe
#   .\build.ps1 -Tests   -> builds and runs the test runner too
param([switch]$Tests)
$ErrorActionPreference = "Stop"
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$csc = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
$src = Join-Path $here "src"
$version = (Select-String -Path (Join-Path $src "Config.cs") -Pattern 'Version = "([^"]+)"').Matches[0].Groups[1].Value
$dist = Join-Path $here "dist"
New-Item -ItemType Directory -Force $dist | Out-Null
$refs = @("/r:System.dll", "/r:System.Core.dll", "/r:System.Drawing.dll", "/r:System.Windows.Forms.dll", "/r:System.Web.Extensions.dll", "/r:Microsoft.VisualBasic.dll")
$common = @("/nologo", "/optimize+", "/platform:x64", "/codepage:65001", "/warn:4", "/nowarn:0649,0169,0414") + $refs

$core = @("Native.cs", "Config.cs", "Dsp.cs", "AudioSystem.cs", "Capture.cs", "Engine.cs") | ForEach-Object { Join-Path $src $_ }
$uiDir = Join-Path $src "Ui"
$ui = @()
if (Test-Path $uiDir) { $ui = Get-ChildItem $uiDir -Filter *.cs | ForEach-Object { $_.FullName } }

if ($Tests) {
    $testExe = Join-Path $dist "tests.exe"
    & $csc @common /target:exe "/out:$testExe" @core (Join-Path $uiDir "Updater.cs") (Join-Path $here "tests\Tests.cs")
    if ($LASTEXITCODE -ne 0) { throw "test build failed" }
    & $testExe
    if ($LASTEXITCODE -ne 0) { throw "tests failed" }
}

if ($ui) {
    # csc mangles non-ASCII output names, so build under an ASCII name and rename
    # the app name is read from Config.cs (this script is not saved with a BOM, so Windows PowerShell can't hold Korean literals)
    $appName = (Select-String -Path (Join-Path $src "Config.cs") -Encoding UTF8 -Pattern 'const string Name = "([^"]+)"').Matches[0].Groups[1].Value
    $exe = Join-Path $dist ("$appName v$version.exe")
    $tmp = Join-Path $dist "SoundBalancer.build.exe"
    $icon = Join-Path $here "app_icon.ico"
    & $csc @common /target:winexe "/out:$tmp" "/win32icon:$icon" "/resource:$icon,app.ico" "/win32manifest:$(Join-Path $here 'app.manifest')" @core @ui
    if ($LASTEXITCODE -ne 0) { throw "build failed" }
    Move-Item -Force $tmp $exe
    Write-Output "built $exe"
}
