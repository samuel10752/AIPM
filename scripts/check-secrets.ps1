# Verifica se algum segredo ou arquivo indevido está prestes a entrar no repositório.
#
# Uso:
#   .\scripts\check-secrets.ps1            # varre a pasta do projeto
#   .\scripts\check-secrets.ps1 -StagedOnly # só o que está no índice do Git (pre-commit)
#
# Sai com código 1 quando encontra algo. É o que o hook de pré-commit roda.
param(
    [string]$Path = (Split-Path -Parent $PSScriptRoot),
    [switch]$StagedOnly
)

$ErrorActionPreference = 'Stop'

# Pastas que não têm código-fonte nosso (build, saídas, o próprio Git).
$skipDirs = @('bin', 'obj', 'publish', 'artifacts', 'node_modules', '.git', 'output',
              'TestResults', 'corrompido-20261231-124159', 'backups', 'logs')

# Extensões que nunca podem estar no repositório (dados do app, instalador, binários).
$forbiddenExtensions = @('.db', '.db-wal', '.db-shm', '.sqlite', '.msi', '.wixpdb', '.wixobj',
                         '.exe', '.dll', '.pfx', '.p12', '.key', '.pem')

# Nomes que nunca podem estar no repositório.
$forbiddenNames = @('.env', 'secrets.json')

# Chaves de mentira usadas nos testes. Qualquer outra coisa com cara de chave é bloqueada.
$fakeKeyPrefixes = @('sk-teste', 'sk-salva', 'sk-local', 'sk-exemplo',
                     'sk-fake', 'chave-local', 'chave-do-provedor')

# Padrões de segredo. O grupo 'valor' é o texto suspeito.
$patterns = @(
    @{ Nome = 'chave de provedor (sk-...)'; Regex = 'sk-[A-Za-z0-9_\-]{20,}' },
    @{ Nome = 'chave selada do app Claude Desktop'; Regex = '__sealed__:v1:[A-Za-z0-9+/=]{40,}' },
    @{ Nome = 'token de API em variável'; Regex = '(ANTHROPIC_AUTH_TOKEN|ANTHROPIC_API_KEY|OPENAI_API_KEY|AIPM_LIVE_KEY)\s*[:=]\s*["'']?(?<valor>[A-Za-z0-9_\-\.]{20,})' },
    @{ Nome = 'chave em cabeçalho HTTP'; Regex = '[xX]-api-key["'']?\s*[:=]\s*["'']?(?<valor>[A-Za-z0-9_\-\.]{20,})' },
    @{ Nome = 'Bearer com valor longo'; Regex = 'Bearer\s+(?<valor>[A-Za-z0-9_\-\.]{30,})' }
)

$problems = New-Object System.Collections.Generic.List[string]

function Get-Arquivos {
    param([bool]$UsarGit)

    if ($StagedOnly) {
        # No pre-commit interessa só o que vai no commit (funciona no Git Bash e no PowerShell).
        $lista = & git -C $Path diff --cached --name-only --diff-filter=ACM 2>$null
        return $lista | Where-Object { $_ } | ForEach-Object { Join-Path $Path $_ }
    }

    if ($UsarGit) {
        # Com repositório, vale exatamente o que o Git levaria: rastreados + não ignorados.
        # Assim os AIPM-*.msi da raiz (build local, no .gitignore) não são alarme falso,
        # mas um `git add -f` neles continua sendo pego pelo -StagedOnly do pre-commit.
        $lista = & git -C $Path ls-files --cached --others --exclude-standard 2>$null
        if ($LASTEXITCODE -eq 0) {
            return $lista | Where-Object { $_ } | ForEach-Object { Join-Path $Path $_ }
        }
    }

    $resultado = New-Object System.Collections.Generic.List[string]
    $pilha = New-Object System.Collections.Generic.Stack[string]
    $pilha.Push($Path)
    while ($pilha.Count -gt 0) {
        $atual = $pilha.Pop()
        foreach ($dir in [System.IO.Directory]::GetDirectories($atual)) {
            $nome = [System.IO.Path]::GetFileName($dir)
            if ($skipDirs -contains $nome) { continue }
            $pilha.Push($dir)
        }
        foreach ($arquivo in [System.IO.Directory]::GetFiles($atual)) { $resultado.Add($arquivo) }
    }
    return $resultado
}

# Arquivos proibidos (banco, instalador, binario) só fazem sentido quando existe Git:
# aí o .gitignore já os exclui e o check confirma que nenhum entrou por engano.
# Sem repositório, os .msi da raiz são só build local e não são problema.
$temGit = $StagedOnly -or (Test-Path (Join-Path $Path '.git'))
$arquivos = Get-Arquivos -UsarGit $temGit

foreach ($arquivo in $arquivos) {
    if (-not (Test-Path -LiteralPath $arquivo -PathType Leaf)) { continue }
    $relativo = $arquivo.Substring($Path.Length).TrimStart('\', '/')
    $extensao = [System.IO.Path]::GetExtension($arquivo).ToLowerInvariant()
    $nome = [System.IO.Path]::GetFileName($arquivo).ToLowerInvariant()

    if ($temGit -and $forbiddenExtensions -contains $extensao) {
        $problems.Add(("arquivo proibido no repositorio: {0}" -f $relativo))
        continue
    }
    if ($forbiddenNames -contains $nome) {
        $problems.Add(("arquivo proibido no repositorio: {0}" -f $relativo))
        continue
    }

    # Só texto: binário não é lido (e já foi barrado acima quando é o caso).
    $info = Get-Item -LiteralPath $arquivo
    if ($info.Length -gt 2MB) { continue }
    try { $conteudo = [System.IO.File]::ReadAllText($arquivo) }
    catch { continue }
    if ($conteudo.Contains([char]0)) { continue }   # binário disfarçado

    $linha = 1
    foreach ($trecho in ($conteudo -split "`r?`n")) {
        foreach ($padrao in $patterns) {
            foreach ($achado in [regex]::Matches($trecho, $padrao.Regex)) {
                $valor = if ($achado.Groups['valor'].Success) { $achado.Groups['valor'].Value } else { $achado.Value }
                $deMentira = $false
                foreach ($prefixo in $fakeKeyPrefixes) {
                    if ($valor.StartsWith($prefixo, [StringComparison]::OrdinalIgnoreCase)) { $deMentira = $true; break }
                }
                if ($deMentira) { continue }

                # Não imprime a chave: só onde ela está e o tipo.
                $problems.Add(("{0}:{1} - {2}" -f $relativo, $linha, $padrao.Nome))
                break
            }
        }
        $linha++
    }
}

if ($problems.Count -eq 0) {
    Write-Host "OK: nada com cara de segredo e nenhum arquivo proibido." -ForegroundColor Green
    exit 0
}

Write-Host ""
Write-Host "Commit bloqueado: encontrei segredo ou arquivo que nao pode ir para o repositorio." -ForegroundColor Red
Write-Host ""
foreach ($p in $problems) { Write-Host "  - $p" -ForegroundColor Yellow }
Write-Host ""
Write-Host "Chave de provedor fica cifrada (DPAPI) em %LOCALAPPDATA%\AIPM\aipm.db, no computador."
Write-Host "Para testes, use chave ficticia (sk-teste..., sk-exemplo...)."
Write-Host "Se for falso positivo, ajuste `$fakeKeyPrefixes em scripts\check-secrets.ps1."
exit 1
