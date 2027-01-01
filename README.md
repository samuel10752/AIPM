# AIPM — AI Provider Manager

Painel e **gateway local** para provedores de IA: você cadastra os provedores uma vez e aponta seus
clientes (Claude Code, VS Code, Codex, terminal, scripts) para um único endereço em
`http://127.0.0.1:8765`. O AIPM escolhe o provedor, traduz o protocolo e troca de provedor quando um
falha.

![Painel do AIPM](assets/painel.png)

## Demonstração em vídeo

Visão geral em 15 segundos — o painel, o cadastro de um provedor e a fila de roteamento
(o GIF roda sozinho):

![Painel, cadastro de provedor e roteamento no AIPM](assets/demo.gif)

O vídeo completo tem **1min19, com narração**, e passa pelo painel, roteamento, monitoramento, logs
e configurações: **[assistir em assets/demo.mp4](assets/demo.mp4)**.

## O que ele faz

| Recurso | Como funciona |
|---|---|
| **Vários provedores** | Anthropic Messages, OpenAI Chat Completions, OpenAI Responses e HTTP próprio. O gateway converte na entrada e na saída, inclusive no streaming. |
| **Origem da chamada** | Descobre quem chamou pelo processo dono do socket e pela cadeia de pais: `VS Code`, `Claude Desktop`, `Terminal` ou `Outros`. |
| **Roteamento** | Modo manual (provedor ativo) ou automático, escolhendo por prioridade, menor latência, primeiro disponível ou suporte ao modelo pedido. Dá para vincular um provedor por programa. |
| **Failover** | Em queda, 429, 401 ou 5xx o gateway passa para o próximo provedor da fila, com cooldown e circuit breaker. |
| **Modelo por provedor** | O cliente pede `claude-opus-5-6`; se o provedor só conhece outro nome, o AIPM troca pelo modelo principal dele e **aprende** o apelido para não pagar o 404 de novo. |
| **Lista de modelos** | `GET /v1/models` responde na hora com o que está cadastrado e atualiza em segundo plano com o que cada provedor anuncia. |
| **Histórico e saúde** | Toda chamada vira um registro com origem, provedor, status, duração e motivo do fallback. O painel mostra latência e estado de cada provedor. |
| **Integrações** | Botões que gravam a URL e a chave local nos arquivos certos: `~/.claude/settings.json`, configurações do VS Code, `~/.codex/config.toml` e o app Claude Desktop — sempre com backup antes. |

## Requisitos

- Windows 10 ou 11 (x64)
- [.NET 10 SDK](https://dotnet.microsoft.com/download)
- WiX 6 (`dotnet tool install --global wix`) — só para gerar o instalador

## Compilar e rodar

```powershell
dotnet restore
dotnet build src/AIPM.Desktop
dotnet run --project src/AIPM.Desktop
```

O app abre na bandeja do Windows; o gateway sobe em `http://127.0.0.1:8765`.

## Instalador

Pronto para instalar: baixe o `.msi` da [versão mais recente](https://github.com/samuel10752/AIPM/releases/latest).
Para gerar o seu:

```powershell
.\scripts\build-msi.ps1 -Version 1.0.0
```

Gera `AIPM-1.0.0.msi` na raiz. O instalador registra o app para iniciar com o Windows e cria os
atalhos no menu Iniciar.

## Como usar

1. Abra **Provedores**, escolha um preset (Anthropic ou OpenAI) ou digite a URL base do seu provedor,
   cole a chave e clique em **Salvar**.
2. Confira em **Roteamento** o modo e a ordem de preferência.
3. Em **Configurações**, clique em **Aplicar** no cliente que você usa — ou aponte o cliente à mão
   para o endereço local:

   ```powershell
   $env:ANTHROPIC_BASE_URL = "http://127.0.0.1:8765"
   $env:ANTHROPIC_AUTH_TOKEN = "<chave local do gateway>"
   ```

4. Acompanhe as chamadas em **Logs** e o consumo em **Monitoramento**.

## Onde ficam os dados

- Banco: `%LOCALAPPDATA%\AIPM\aipm.db` (SQLite, com 5 backups automáticos)
- Logs: `%LOCALAPPDATA%\AIPM\logs`
- **Chaves de provedor**: cifradas com DPAPI do usuário, na coluna `SealedKey` do banco. Nunca em
  arquivo de projeto, nunca em texto puro.

## Segurança

Este repositório não contém chave nenhuma. Três travas garantem isso:

- `.gitignore` — banco, backups, logs, `.env*`, `*.pfx`, `*.key`, `*.msi`, `bin/`, `obj/`, `publish/`.
- `scripts/check-secrets.ps1` — varre a árvore (ou só o que está no índice) atrás de `sk-…`,
  `__sealed__:`, cabeçalhos de chave e arquivos proibidos. Não imprime o valor, só `arquivo:linha`.
- `scripts/install-git-hooks.ps1` — instala o hook de pre-commit que roda o scanner acima.

```powershell
.\scripts\check-secrets.ps1
```

## Testes

```powershell
dotnet test tests/AIPM.UnitTests
dotnet test tests/AIPM.Gateway.Tests
dotnet test tests/AIPM.ProviderAdapters.Tests
dotnet test tests/AIPM.IntegrationTests
dotnet test tests/AIPM.EndToEndTests
dotnet test tests/AIPM.SecurityTests
dotnet test tests/AIPM.Desktop.Tests
```

## Estrutura

| Pasta | O que tem |
|---|---|
| `src/AIPM.Core` | Entidades, contratos, roteamento, failover, tradução de protocolo |
| `src/AIPM.Infrastructure` | EF Core + SQLite, DPAPI, repositórios, recuperação do banco |
| `src/AIPM.ProviderAdapters` | Um adaptador por protocolo de provedor |
| `src/AIPM.Gateway` | API HTTP local (Kestrel), identidade do cliente, endpoints `/v1/*` |
| `src/AIPM.Desktop` | Painel WPF, MVVM, bandeja e integrações com os clientes |
| `src/AIPM.Installer` | Instalador WiX |
| `tests/` | Testes por área (unit, gateway, adaptadores, integração, E2E, segurança, desktop) |
| `tools/AipmLive` | Harness para testar provedores reais pela linha de comando |
| `scripts/` | Geração do instalador, ícone e verificação de segredos |

## Licença

[MIT](LICENSE).
