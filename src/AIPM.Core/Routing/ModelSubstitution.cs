using AIPM.Core.Entities;

namespace AIPM.Core.Routing;

/// <summary>
/// Nome de modelo não é igual em todo provedor. O Claude Code e o app Claude Desktop
/// pedem <c>claude-opus-5-6</c>; um provedor compatível com OpenAI pode chamar o mesmo
/// modelo de <c>claude-sonnet-5.5</c>. Quando o provedor responde "esse modelo não
/// existe", o gateway repete **uma vez** com o modelo do cadastro do provedor
/// (<see cref="Provider.PrimaryModel"/>) — antes a troca de API simplesmente
/// derrubava a sessão do VS Code com 404.
/// </summary>
public static class ModelSubstitution
{
    /// <summary>
    /// Modelo para repetir a requisição, ou <c>null</c> quando não há o que trocar
    /// (provedor sem modelo no cadastro, ou o pedido já é o do cadastro).
    /// </summary>
    public static string? For(Provider provider, string? requestedModel)
    {
        var own = provider.PrimaryModel;
        if (string.IsNullOrWhiteSpace(own)) return null;
        if (string.IsNullOrWhiteSpace(requestedModel)) return own;
        return string.Equals(requestedModel.Trim(), own.Trim(), StringComparison.OrdinalIgnoreCase)
            ? null
            : own;
    }
}
