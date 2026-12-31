using AIPM.Desktop.Services;
using Xunit;

namespace AIPM.Desktop.Tests;

public class SessionInspectorTests
{
    [Theory]
    [InlineData("http://127.0.0.1:8765", "http://127.0.0.1:8765")]
    [InlineData("http://localhost:8765", "http://127.0.0.1:8765")]
    [InlineData("http://127.0.0.1:8765/v1", "http://127.0.0.1:8765")]
    [InlineData("HTTP://127.0.0.1:8765", "http://127.0.0.1:8765")]
    public void Mesmo_host_e_porta_conta_como_gateway(string endpoint, string gateway)
        => Assert.True(SessionInspector.PointsTo(endpoint, gateway));

    [Theory]
    [InlineData("https://api.exemplo.com", "http://127.0.0.1:8765")] // provedor direto
    [InlineData("http://127.0.0.1:9999", "http://127.0.0.1:8765")]          // outra porta
    [InlineData("(padrão da Anthropic)", "http://127.0.0.1:8765")]           // sem variável
    [InlineData("", "http://127.0.0.1:8765")]
    public void Endpoint_diferente_fica_fora_do_gateway(string endpoint, string gateway)
        => Assert.False(SessionInspector.PointsTo(endpoint, gateway));

    [Fact]
    public void Le_as_sessoes_abertas_sem_estourar()
    {
        // Não dá para afirmar quantas sessões existem na máquina que roda o teste,
        // mas a leitura precisa devolver uma lista e nunca lançar.
        var sessions = new SessionInspector().FindOpenSessions("http://127.0.0.1:8765");
        Assert.NotNull(sessions);
        Assert.All(sessions, s => Assert.False(string.IsNullOrWhiteSpace(s.Program)));
    }
}
