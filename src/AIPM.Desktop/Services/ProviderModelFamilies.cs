using AIPM.Core.Entities;

namespace AIPM.Desktop.Services;

/// <summary>
/// Traduz a escolha de modelo do Claude Code para os nomes que o provedor usa.
///
/// A lista de modelos do Claude Code (no VS Code e no terminal) é fixa: Default, Opus,
/// Sonnet, Haiku, Fable. Ela não mostra os modelos que o provedor devolve — o que ela
/// faz é mandar o **id da família** e deixar estas variáveis trocarem o id. Com elas
/// apontando para os modelos do provedor ativo, escolher "Opus 5.6" na extensão manda
/// o nome que o provedor conhece (<c>claude-opus-5.5</c>), sem 404 e sem troca no meio
/// do caminho.
/// </summary>
public static class ProviderModelFamilies
{
    /// <summary>Famílias que o Claude Code conhece, na ordem em que aparecem na tela.</summary>
    private static readonly string[] Families = { "opus", "sonnet", "haiku", "fable" };

    /// <summary>
    /// Variáveis a gravar no ambiente do Claude Code. Só entram as famílias que o
    /// provedor realmente tem — as outras continuam como o Claude Code decidir.
    /// Sem <c>ANTHROPIC_MODEL</c> de propósito (ver comentário abaixo).
    /// </summary>
    public static IReadOnlyList<(string Name, string Value)> Map(
        Provider? provider, IReadOnlyList<ProviderModel> models)
    {
        var result = new List<(string, string)>();
        if (provider is null) return result;

        var names = models
            .Where(m => m.IsEnabled && !string.IsNullOrWhiteSpace(m.ModelId))
            .Select(m => m.ModelId)
            .ToList();
        if (!string.IsNullOrWhiteSpace(provider.PrimaryModel) && !names.Contains(provider.PrimaryModel))
            names.Insert(0, provider.PrimaryModel);

        // ANTHROPIC_MODEL fica de fora de propósito: o app Claude Desktop não define
        // essa variável no ambiente dele, então a nossa venceria lá dentro e mandaria
        // nome de um provedor para outro. As DEFAULT_*_MODEL são seguras porque o
        // próprio app as define (e o ambiente do processo vence o arquivo).

        foreach (var family in Families)
        {
            var chosen = Best(names, family);
            if (chosen is not null)
                result.Add(($"ANTHROPIC_DEFAULT_{family.ToUpperInvariant()}_MODEL", chosen));
        }

        return result;
    }

    /// <summary>
    /// Melhor candidato da família: prefere nomes no formato <c>claude-opus-5.5</c> e a
    /// maior versão. Sem isso, "opus" casaria com <c>claude-opus-4.6</c> só por vir antes.
    /// </summary>
    private static string? Best(IReadOnlyList<string> names, string family)
    {
        var candidates = names
            .Where(n => n.Contains(family, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (candidates.Count == 0) return null;

        return candidates
            .OrderByDescending(n => n.StartsWith($"claude-{family}", StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(n => Version(n))
            .ThenByDescending(n => n.Length)
            .First();
    }

    /// <summary>
    /// Versão numérica tirada do nome (5.5, 4.8, 5...), só para ordenar. O sufixo entre
    /// colchetes é contexto (ex.: <c>claude-opus-5-5[1m]</c>) e não entra na conta — sem
    /// isso o "1m" viraria 55.1 e ganharia de qualquer versão de verdade.
    /// </summary>
    private static double Version(string model)
    {
        var semSufixo = model;
        var colchete = semSufixo.IndexOf('[');
        if (colchete > 0) semSufixo = semSufixo[..colchete];

        var digits = new string(semSufixo.Where(c => char.IsDigit(c) || c == '.').ToArray()).Trim('.');
        return double.TryParse(digits, System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out var value) ? value : 0;
    }
}
