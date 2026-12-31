using System.Text;
using AIPM.Core.Entities;
using AIPM.Infrastructure.Security;
using AIPM.ProviderAdapters;
using Xunit;

namespace AIPM.SecurityTests;

public class SecurityTests
{
    [Fact]
    public void Dpapi_nao_armazena_chave_em_texto_puro()
    {
        var protector = new DpapiCredentialProtector();
        var blob = protector.Protect("sk-exemplo-super-secreta");
        Assert.DoesNotContain("sk-exemplo-super-secreta", Encoding.UTF8.GetString(blob));
        Assert.Equal("sk-exemplo-super-secreta", protector.Unprotect(blob));
    }

    [Fact]
    public void Dpapi_chaves_diferentes_geram_blobs_diferentes()
    {
        var protector = new DpapiCredentialProtector();
        Assert.NotEqual(protector.Protect("mesma-chave"), protector.Protect("mesma-chave"));
    }

    [Theory]
    [InlineData("http://127.0.0.1:8765", true)]
    [InlineData("https://api.exemplo.com", true)]
    [InlineData("https://user:pass@api.exemplo.com", false)] // userinfo: credencial vazando na URL
    [InlineData("ftp://api.exemplo.com", false)]
    [InlineData("javascript:alert(1)", false)]
    public void Endpoint_rejeita_esquema_e_userinfo(string url, bool esperado)
    {
        var adapter = new OpenAiChatCompletionsAdapter();
        Assert.Equal(esperado, adapter.ValidateEndpoint(url, out _));
    }

    [Theory]
    [InlineData("http://127.0.0.1:9000/gerar", false)]
    [InlineData("http://localhost:9000/gerar", false)]
    [InlineData("http://10.0.0.5/gerar", false)]
    [InlineData("http://192.168.1.10/gerar", false)]
    [InlineData("http://169.254.169.254/latest/meta-data", false)] // metadata da nuvem
    [InlineData("https://api.exemplo.com/gerar", true)]
    public void CustomHttp_bloqueia_hosts_privados_por_padrao(string url, bool esperado)
    {
        var adapter = new CustomHttpAdapter();
        Assert.Equal(esperado, adapter.ValidateEndpoint(url, out _));
    }

    [Fact]
    public void RequestLog_nao_tem_campo_de_chave()
    {
        // Logs nunca devem conter chaves: a entidade não tem campo para isso.
        var properties = typeof(RequestLog).GetProperties().Select(p => p.Name).ToArray();
        Assert.DoesNotContain("ApiKey", properties);
        Assert.DoesNotContain("Key", properties);
        Assert.DoesNotContain("Token", properties);
    }

    [Fact]
    public void Provider_valida_url_http_https()
    {
        var provider = new Provider { Name = "X", BaseUrl = "file:///etc/passwd" };
        Assert.Contains("URL base deve ser http:// ou https://.", provider.Validate());
    }
}
