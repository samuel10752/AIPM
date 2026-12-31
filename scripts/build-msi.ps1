# Gera o MSI do AIPM: publica o Desktop (self-contained win-x64) e monta o MSI com WiX 6.
# Uso: .\scripts\build-msi.ps1 [-Version 1.1.0]
#
# O MSI grava a entrada de inicialização em HKLM\...\Run (todos os usuários):
# o app sobe na bandeja junto com o Windows e o gateway já atende o Claude Code
# e o VS Code sem ninguém abrir nada. A caixa "Abrir o AIPM junto com o Windows"
# em Configurações continua sendo a entrada HKCU, para o caso de uso portátil;
# StartupService reconhece a entrada do instalador e não cria uma segunda —
# duas entradas "Run" com o mesmo nome põem dois processos na porta 8765.
param(
    [string]$Version = "1.1.0"
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$installerDir = Join-Path $root "src\AIPM.Installer"
$publishDir = Join-Path $installerDir "publish"

Write-Host "==> Publicando AIPM.Desktop (win-x64, self-contained, ReadyToRun)..."
# PublishReadyToRun: o app é aberto junto com o Windows e a maior parte dos ~4 s
# de abertura era JIT do WPF + ASP.NET. Pré-compilado, a janela aparece antes.
dotnet publish (Join-Path $root "src\AIPM.Desktop\AIPM.Desktop.csproj") `
    -c Release -r win-x64 --self-contained true `
    -p:PublishReadyToRun=true `
    -o $publishDir -p:Version=$Version
if ($LASTEXITCODE -ne 0) { throw "dotnet publish falhou" }

# Os .pdb carregam o caminho da máquina de quem compilou. O MSI vai para release
# pública: nenhum símbolo de depuração entra no pacote.
Get-ChildItem -Path $publishDir -Filter *.pdb -File -ErrorAction SilentlyContinue |
    ForEach-Object { Write-Host "    removendo símbolo: $($_.Name)"; Remove-Item $_.FullName -Force }

# Gera Product.generated.wxs com um <File> por arquivo publicado.
$files = Get-ChildItem -Path $publishDir -File | Sort-Object Name
$sb = [System.Text.StringBuilder]::new()
[void]$sb.AppendLine('<?xml version="1.0" encoding="UTF-8"?>')
[void]$sb.AppendLine('<Wix xmlns="http://wixtoolset.org/schemas/v4/wxs">')
[void]$sb.AppendLine("  <Package Name=`"AIPM`" Manufacturer=`"AIPM`" Version=`"$Version`" UpgradeCode=`"{B7E3A1C2-4D5F-4E6A-9B8C-1F2E3D4C5B6A}`">")
[void]$sb.AppendLine('    <MediaTemplate EmbedCab="yes" CompressionLevel="high" />')
[void]$sb.AppendLine('    <Feature Id="Main" Title="AIPM" Level="1">')
[void]$sb.AppendLine('      <ComponentGroupRef Id="AppFiles" />')
[void]$sb.AppendLine('      <ComponentRef Id="StartMenuShortcut" />')
[void]$sb.AppendLine('      <ComponentRef Id="DesktopShortcut" />')
[void]$sb.AppendLine('      <ComponentRef Id="RunAtStartup" />')
[void]$sb.AppendLine('    </Feature>')
[void]$sb.AppendLine('    <ComponentGroup Id="AppFiles" Directory="INSTALLDIR">')
foreach ($f in $files) {
    $id = "File_" + ($f.Name -replace '[^A-Za-z0-9]', '_')
    [void]$sb.AppendLine("      <File Id=`"$id`" Name=`"$($f.Name)`" Source=`"publish\$($f.Name)`" />")
}
[void]$sb.AppendLine('    </ComponentGroup>')
[void]$sb.AppendLine('    <StandardDirectory Id="ProgramFiles64Folder">')
[void]$sb.AppendLine('      <Directory Id="INSTALLDIR" Name="AIPM" />')
[void]$sb.AppendLine('    </StandardDirectory>')
[void]$sb.AppendLine('    <StandardDirectory Id="DesktopFolder" />')
[void]$sb.AppendLine('    <StandardDirectory Id="ProgramMenuFolder">')
[void]$sb.AppendLine('      <Directory Id="ApplicationProgramsFolder" Name="AIPM" />')
[void]$sb.AppendLine('    </StandardDirectory>')
[void]$sb.AppendLine('    <Component Id="StartMenuShortcut" Directory="ApplicationProgramsFolder" Guid="{11111111-2222-3333-4444-555555555501}">')
[void]$sb.AppendLine('      <Shortcut Id="StartMenuShortcut" Name="AIPM" Target="[INSTALLDIR]AIPM.exe" WorkingDirectory="INSTALLDIR" />')
[void]$sb.AppendLine('      <RemoveFile Id="StartMenuShortcutRemove" Name="AIPM.lnk" On="uninstall" />')
[void]$sb.AppendLine('    </Component>')
[void]$sb.AppendLine('    <Component Id="DesktopShortcut" Directory="DesktopFolder" Guid="{11111111-2222-3333-4444-555555555502}">')
[void]$sb.AppendLine('      <Shortcut Id="DesktopShortcut" Name="AIPM" Target="[INSTALLDIR]AIPM.exe" WorkingDirectory="INSTALLDIR" />')
[void]$sb.AppendLine('      <RemoveFile Id="DesktopShortcutRemove" Name="AIPM.lnk" On="uninstall" />')
[void]$sb.AppendLine('    </Component>')
# Início com o Windows logo na instalação. HKLM (todos os usuários) e não HKCU:
# o MSI roda elevado e gravaria no hive de quem instalou, que pode não ser quem
# usa a máquina. A caixa em Configurações continua existindo para o caso portátil;
# StartupService reconhece esta entrada e não cria uma segunda (duas entradas =
# dois processos disputando a porta 8765).
[void]$sb.AppendLine('    <Component Id="RunAtStartup" Directory="INSTALLDIR" Guid="{11111111-2222-3333-4444-555555555503}">')
[void]$sb.AppendLine('      <RegistryValue Root="HKLM" Key="Software\Microsoft\Windows\CurrentVersion\Run" Name="AIPM"')
[void]$sb.AppendLine('                     Type="string" Value="&quot;[INSTALLDIR]AIPM.exe&quot; --tray" KeyPath="yes" />')
[void]$sb.AppendLine('    </Component>')
[void]$sb.AppendLine('  </Package>')
[void]$sb.AppendLine('</Wix>')
[System.IO.File]::WriteAllText((Join-Path $installerDir "Product.generated.wxs"), $sb.ToString())

Write-Host "==> Gerando MSI (WiX 6)..."
Push-Location $installerDir
try {
    wix build -arch x64 -o (Join-Path $root "AIPM-$Version.msi") Product.generated.wxs
    if ($LASTEXITCODE -ne 0) { throw "wix build falhou" }
} finally { Pop-Location }

Write-Host "MSI gerado: $root\AIPM-$Version.msi"
