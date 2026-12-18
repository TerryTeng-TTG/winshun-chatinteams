# build.ps1 — 把 TeamsUia.cs 编译成 TeamsUia.dll，插件启动时直接加载，省掉现场编译的时间。
# 改了 TeamsUia.cs 之后运行一次：  powershell -NoProfile -ExecutionPolicy Bypass -File .\build.ps1
# 不运行也没关系：DLL 比源码旧时，main.ps1 会自动改为现场编译源码。

if ($PSVersionTable.PSEdition -eq 'Core') {
    # 插件跑在 Windows PowerShell 5.1（.NET Framework）上，DLL 也要用它来编译。
    & "$env:SystemRoot\System32\WindowsPowerShell\v1.0\powershell.exe" -NoProfile -ExecutionPolicy Bypass -File $PSCommandPath
    exit $LASTEXITCODE
}

$ErrorActionPreference = 'Stop'
$cs = Join-Path $PSScriptRoot 'TeamsUia.cs'
$dll = Join-Path $PSScriptRoot 'TeamsUia.dll'
$tmp = Join-Path ([IO.Path]::GetTempPath()) ("TeamsUia-{0}.dll" -f [guid]::NewGuid().ToString('N'))
Add-Type -ReferencedAssemblies UIAutomationClient, UIAutomationTypes, WindowsBase, System.Core `
    -TypeDefinition ([IO.File]::ReadAllText($cs, [Text.Encoding]::UTF8)) -OutputAssembly $tmp -OutputType Library
Move-Item -LiteralPath $tmp -Destination $dll -Force
$item = Get-Item -LiteralPath $dll
'{0}  {1:N0} bytes  {2}' -f $item.Name, $item.Length, $item.LastWriteTime
