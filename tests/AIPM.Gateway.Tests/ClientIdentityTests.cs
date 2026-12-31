using AIPM.Core.Entities;
using AIPM.Gateway;
using Xunit;

namespace AIPM.Gateway.Tests;

/// <summary>
/// A origem da requisição é o que separa "o Claude Code está usando o gateway"
/// de "alguém chamou com curl". O processo dono do socket é a fonte principal;
/// o User-Agent só entra quando ele não pode ser resolvido.
/// </summary>
public class ClientIdentityTests
{
    [Theory]
    [InlineData("claude-cli/2.1.358 (external, cli)", "Claude Code")]
    [InlineData("codex_cli_rs/0.180.0 (Windows 10.0)", "Codex")]
    [InlineData("curl/8.4.0", "curl")]
    [InlineData("python-requests/2.31.0", "Script Python")]
    [InlineData("insomnia/9.3.0", "Insomnia")]
    public void Reconhece_o_cliente_pelo_user_agent(string agent, string esperado)
    {
        var info = ClientIdentity.FromUserAgent(agent);

        Assert.Equal(esperado, info.Name);
        Assert.Equal(agent, info.Detail);
    }

    [Fact]
    public void User_agent_desconhecido_aparece_como_veio()
    {
        var info = ClientIdentity.FromUserAgent("MeuApp/1.0");

        Assert.Equal("MeuApp/1.0", info.Name);
    }

    [Fact]
    public void Sem_user_agent_e_sem_processo_fica_desconhecido()
    {
        var info = ClientIdentity.Resolve(null, 0, null);

        Assert.Equal(ClientInfo.Unknown, info);
    }
}
