namespace AIPM.Gateway;

/// <summary>
/// Memória curta da lista de modelos do <c>/v1/models</c>.
///
/// Listar modelos é a chamada mais lenta do gateway: cada provedor responde no ritmo
/// dele: um provedor lento leva ~14 s. O VS Code chama essa rota ao abrir a sessão e ao abrir
/// a escolha de modelo, então perguntar tudo de novo a cada vez deixava a extensão
/// esperando. A lista muda raramente: fica guardada por <see cref="Ttl"/> e, se a
/// nova consulta voltar vazia ou falhar, a anterior continua valendo.
/// </summary>
public sealed class ModelCatalogCache
{
    public static readonly TimeSpan Ttl = TimeSpan.FromMinutes(10);

    private IReadOnlyList<string> _models = Array.Empty<string>();
    private DateTimeOffset _fetchedAt = DateTimeOffset.MinValue;
    private int _refreshing;

    public bool IsFresh => _models.Count > 0 && DateTimeOffset.UtcNow - _fetchedAt < Ttl;

    public IReadOnlyList<string> Models => _models;

    /// <summary>Uma atualização por vez: a rota é chamada várias vezes seguidas.</summary>
    public bool TryBeginRefresh() => Interlocked.CompareExchange(ref _refreshing, 1, 0) == 0;

    public void EndRefresh() => Interlocked.Exchange(ref _refreshing, 0);

    /// <summary>Guarda a lista nova; lista vazia não apaga a anterior.</summary>
    public void Store(IReadOnlyList<string> models)
    {
        if (models.Count == 0) return;
        _models = models;
        _fetchedAt = DateTimeOffset.UtcNow;
    }
}
