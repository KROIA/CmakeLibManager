# Loads src/CmakeLibManager.VS/DependenciesControl.xaml outside VS with sample rows, in a fake dark theme, and renders it to a PNG.
# Catches XAML typos (they only show up at runtime in VS otherwise) and text that ignores the theme colour. Needs Windows PowerShell 5.1 (WPF):
#   powershell -NoProfile -STA -ExecutionPolicy Bypass -File tests\XamlCheck.ps1 <out.png>
param([Parameter(Mandatory)] $png)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName PresentationFramework
$vsShell = Get-ChildItem 'C:\Program Files\Microsoft Visual Studio\*\*\Common7\IDE\PublicAssemblies\Microsoft.VisualStudio.Shell.15.0.dll' | Select-Object -First 1
[void][Reflection.Assembly]::LoadFrom($vsShell.FullName)

# VS supplies these styles at runtime. Stand-ins go into application resources, before parsing.
$keys = [Microsoft.VisualStudio.Shell.VsResourceKeys]
$app = New-Object Windows.Application
$app.Resources.Add($keys::ButtonStyleKey, (New-Object Windows.Style ([Windows.Controls.Button])))
$app.Resources.Add($keys::CheckBoxStyleKey, (New-Object Windows.Style ([Windows.Controls.CheckBox])))
$app.Resources.Add($keys::TextBoxStyleKey, (New-Object Windows.Style ([Windows.Controls.TextBox])))
$app.Resources.Add($keys::ComboBoxStyleKey, (New-Object Windows.Style ([Windows.Controls.ComboBox])))
$themeText = [Windows.Media.Brushes]::Gold   # stand-in for VS's text colour; every text must end up with it
$app.Resources.Add([Microsoft.VisualStudio.Shell.VsBrushes]::WindowTextKey, $themeText)
$template = [Windows.Markup.XamlReader]::Parse([IO.File]::ReadAllText("$PSScriptRoot\..\src\CmakeLibManager.VS\DependenciesControl.xaml"))

# Same property names as DependenciesViewModel / DependencyRow / SettingRow.
$flag = [pscustomobject]@{ Name='SOMELIB_FEATURE'; IsBool=$true; IsText=$false; On=$true; Text='ON'; ToolTip='doc'; Note='the build still uses OFF (cached)'; HasNote=$true }
$path = [pscustomobject]@{ Name='SOMELIB_DIR'; IsBool=$false; IsText=$true; On=$false; Text=''; ToolTip='doc'; Note=''; HasNote=$false }
$flag2 = [pscustomobject]@{ Name='NO_EXAMPLES'; IsBool=$true; IsText=$false; On=$false; Text='False'; ToolTip='doc'; Note=''; HasNote=$false }
$row = [pscustomobject]@{ Name='SomeLib'; State='2 behind'; Note='note'; HasNote=$true; Current='e3a548a  2026-11-12  main'; HasCurrent=$true
  Latest='abcdef0  2026-11-20'; HasLatest=$true; Changes='2 new commits: 1 header'; Commits="a`nb"; HasCommits=$true; CanUpdate=$true; CanRevert=$true
  Attention=$true; GitUrl='https://github.com/someone/SomeLib.git'; HasGitUrl=$true; GitToolTip='Open'; Rebuild='236 files to recompile: MyLib_shared 38, MyLib_static 38, OtherLib_shared 22'; HasRebuild=$true; Via='OtherLib'; HasVia=$true
  CanRemove=$true; RemoveToolTip='Remove'; Settings=@($flag, $path, $flag2); HasSettings=$true; Expanded=$true; ShowCommits=$true }
$chip = [pscustomobject]@{ Label='Core  x'; ToolTip='Remove' }
$cxx = [pscustomobject]@{ Name='CMAKE_CXX_STANDARD'; IsBool=$false; IsChoice=$true; IsList=$false; ToolTip='doc'; Note=''; HasNote=$false; Choices=@('17','20','23'); Choice='20'; On=$false; Modules=@(); AddChoices=@() }
$qt = [pscustomobject]@{ Name='QT_MODULES'; IsBool=$false; IsChoice=$false; IsList=$true; ToolTip='doc'; Note=''; HasNote=$false; Choices=@(); Choice=''; On=$false; Modules=@($chip, $chip, $chip); AddChoices=@('Sql','Xml') }
$deploy = [pscustomobject]@{ Name='QT_DEPLOY'; IsBool=$true; IsChoice=$false; IsList=$false; ToolTip='doc'; Note='the build uses OFF (from CMakePresets.json or the build cache)'; HasNote=$true; Choices=@(); Choice='ON'; On=$true; Modules=@(); AddChoices=@() }
$entry = [pscustomobject]@{ Name='NewLib'; Description='A library from the catalog'; ToolTip='Add' }
$vm = [pscustomobject]@{ Header='MyLib 0.1.0'; Message='msg'; Idle=$true; Rows=@($row); ShowCatalog=$true; CatalogRows=@($entry)
  ShowConsumers=$true; ConsumerRows=@([pscustomobject]@{ Name='SomeApp'; State='2 behind  6a43437 2026-10-20'; ToolTip='E:\x'; CanUpdate=$true; UpdateToolTip='Update' })
  ShowRelease=$true; Version='1.0.0'; ConsumersNote='No template project in E:\x uses MyLib.'; HasConsumersNote=$true; ShowSettings=$true; AllowIssuesOnOtherOwners=$false; ShowProject=$true; ProjectRows=@($cxx, $qt, $deploy)
  HasUpdate=$true; CanInstallUpdate=$true; UpdateText='CmakeLibManager 0.9.0 is available (installed: 0.8.0).' }

$content = New-Object Windows.Controls.ContentControl -Property @{ ContentTemplate = $template; Content = $vm }
$root = New-Object Windows.Controls.Border -Property @{ Child = $content; Background = [Windows.Media.Brushes]::Black }   # dark tool window
$w = New-Object Windows.Window -Property @{ Content = $root; Width = 320; Height = 900; ShowInTaskbar = $false; WindowStyle = 'None'; Left = -2000 }
$w.Show()   # throws a XamlParseException (inner exception names the problem) when the XAML is broken
$w.UpdateLayout()

function Find-All($v, $type) {
  for ($i = 0; $i -lt [Windows.Media.VisualTreeHelper]::GetChildrenCount($v); $i++) {
    $ch = [Windows.Media.VisualTreeHelper]::GetChild($v, $i); if ($ch -is $type) { $ch }; Find-All $ch $type }
}
function In-Button($v) { while ($v) { if ($v -is [Windows.Controls.Button] -or $v -is [Windows.Controls.ComboBox]) { return $true }; $v = [Windows.Media.VisualTreeHelper]::GetParent($v) }; $false }
# Buttons and combo boxes get their colours from VS's styles, which are only stand-ins here.
$offTheme = Find-All $w ([Windows.Controls.TextBlock]) |
  Where-Object { $_.Text -and -not (In-Button $_) -and $_.Foreground.Color -ne $themeText.Color } | ForEach-Object { $_.Text }
$checks = @(Find-All $w ([Windows.Controls.CheckBox])).Count
$boxes = @(Find-All $w ([Windows.Controls.TextBox])).Count
$combos = @(Find-All $w ([Windows.Controls.ComboBox])).Count
$noTip = Find-All $w ([Windows.Controls.Button]) | Where-Object { -not $_.ToolTip } | ForEach-Object { $_.Content }
$bmp = New-Object Windows.Media.Imaging.RenderTargetBitmap 320, 900, 96, 96, ([Windows.Media.PixelFormats]::Pbgra32)
$bmp.Render($root)
$enc = New-Object Windows.Media.Imaging.PngBitmapEncoder
$enc.Frames.Add([Windows.Media.Imaging.BitmapFrame]::Create($bmp))
$fs = [IO.File]::Create($png); $enc.Save($fs); $fs.Close()
$w.Close()
if ($offTheme) { "FAILED: text not in the theme colour (unreadable in dark or light mode): " + ($offTheme -join ' | '); exit 1 }
if ($noTip) { "FAILED: buttons without a tooltip: " + ($noTip -join ' | '); exit 1 }
if ($checks -lt 2 -or $boxes -lt 1 -or $combos -lt 2) { "FAILED: setting controls missing (checkboxes $checks, text boxes $boxes, combo boxes $combos)"; exit 1 }
"xaml ok, rendered to $png"
