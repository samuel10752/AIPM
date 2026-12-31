<#
  Instala o hook de pre-commit do AIPM.

  O hook roda scripts\check-secrets.ps1 -StagedOnly antes de cada commit e
  recusa o commit que tenha chave de provedor, banco, instalador ou qualquer
  coisa que nao pode ir para o GitHub.

  Uso:
    .\scripts\install-git-hooks.ps1          # instala (a pasta precisa ser repositorio Git)
    .\scripts\install-git-hooks.ps1 -Init    # cria o repositorio (branch teste) e instala
#>
[CmdletBinding()]
param(
    [string]$Path = '',
    [switch]$Init
)

$ErrorActionPreference = 'Stop'

# $PSScriptRoot nao chega preenchido no bloco de parametros do PowerShell 5.1.
if ([string]::IsNullOrWhiteSpace($Path)) {
    $Path = Split-Path -Parent $MyInvocation.MyCommand.Path
    $Path = Split-Path -Parent $Path
}
$Path = (Resolve-Path -LiteralPath $Path).Path

function Write-Passo($texto) { Write-Host "  $texto" }

if (-not (Test-Path -LiteralPath $Path)) {
    throw "Pasta nao encontrada: $Path"
}

$gitDir = Join-Path $Path '.git'

if (-not (Test-Path -LiteralPath $gitDir)) {
    if (-not $Init) {
        Write-Host ''
        Write-Host 'Esta pasta ainda nao e um repositorio Git, entao nao ha hook para instalar.' -ForegroundColor Yellow
        Write-Host 'O .gitignore e o scripts\check-secrets.ps1 ja estao prontos e valem no primeiro commit.'
        Write-Host ''
        Write-Host 'Para versionar e publicar (branch teste, como manda o CLAUDE.md):'
        Write-Host '  .\scripts\install-git-hooks.ps1 -Init'
        Write-Host ''
        exit 0
    }

    Write-Passo 'git init -b teste'
    & git -C $Path init -b teste --quiet
    if ($LASTEXITCODE -ne 0) { throw 'git init falhou.' }
}

$hooksDir = Join-Path $gitDir 'hooks'
if (-not (Test-Path -LiteralPath $hooksDir)) {
    New-Item -ItemType Directory -Path $hooksDir -Force | Out-Null
}

$hookPath = Join-Path $hooksDir 'pre-commit'
$scriptRelativo = '../../scripts/check-secrets.ps1'

# Hook em sh (o Git for Windows executa com bash) chamando o scanner em PowerShell.
$hook = @"
#!/bin/sh
# Instalado por scripts/install-git-hooks.ps1 - nao edite a mao.
echo "Conferindo segredos antes do commit..."
powershell -NoProfile -ExecutionPolicy Bypass -File "`$(dirname "`$0")/$scriptRelativo" -StagedOnly
status=`$?
if [ `$status -ne 0 ]; then
  echo ""
  echo "Commit recusado: resolva os itens acima (ou use 'git commit --no-verify' se for falso positivo)."
fi
exit `$status
"@

# Escreve LF puro: o Git for Windows quer o hook sem CRLF.
$utf8SemBom = New-Object System.Text.UTF8Encoding($false)
[System.IO.File]::WriteAllText($hookPath, ($hook -replace "`r`n", "`n"), $utf8SemBom)

Write-Passo "hook instalado: $hookPath"
Write-Passo 'testando o scanner na arvore atual...'

& powershell -NoProfile -ExecutionPolicy Bypass -File (Join-Path $Path 'scripts\check-secrets.ps1')
if ($LASTEXITCODE -ne 0) {
    Write-Host ''
    Write-Host 'O scanner encontrou pendencias acima. O hook esta instalado, mas arrume isso antes do proximo commit.' -ForegroundColor Yellow
}

Write-Host ''
Write-Host 'Pronto. Chaves ficam cifradas (DPAPI) em %LOCALAPPDATA%\AIPM\aipm.db - nunca no repositorio.' -ForegroundColor Green
