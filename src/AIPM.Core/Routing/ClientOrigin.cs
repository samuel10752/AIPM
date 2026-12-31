using AIPM.Core.Entities;

namespace AIPM.Core.Routing;

/// <summary>
/// De onde veio a requisição, em uma palavra que serve de chave de configuração:
/// "VS Code", "Claude Desktop", "Terminal" ou "Outros".
///
/// O <see cref="ClientInfo.Detail"/> já traz "<c>VS Code · claude.exe</c>" — o primeiro
/// pedaço é exatamente o que separa uma sessão do VS Code de uma sessão do app Claude
/// Desktop, que é o que o usuário precisa para dar um provedor diferente a cada um.
/// </summary>
public static class ClientOrigin
{
    public const string Other = "Outros";

    /// <summary>Origens que a tela oferece para vincular a um provedor.</summary>
    public static readonly IReadOnlyList<string> Known = new[] { "VS Code", "Claude Desktop", "Terminal" };

    private const string Separator = " · ";

    public static string Of(ClientInfo? client) => Of(client?.Detail);

    public static string Of(string? detail)
    {
        if (string.IsNullOrWhiteSpace(detail)) return Other;
        var split = detail.IndexOf(Separator, StringComparison.Ordinal);
        if (split <= 0) return Other;
        var host = detail[..split];
        // O User-Agent cai aqui como detalhe inteiro: sem " · " não há host identifica.
        return string.IsNullOrWhiteSpace(host) ? Other : host;
    }

    /// <summary>Chave em app_settings onde fica o provedor vinculado a esta origem.</summary>
    public static string SettingKey(string origin) => "routing:origin:" + origin;
}
