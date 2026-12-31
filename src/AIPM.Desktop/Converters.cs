using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;

// O projeto referencia WinForms (ícone da bandeja) além do WPF, então Brush,
// Color, Point e Application existem nos dois namespaces. Aliases evitam os
// CS0104 sem precisar qualificar cada uso no meio do código.
using MediaBrush = System.Windows.Media.Brush;
using MediaColor = System.Windows.Media.Color;
using MediaPoint = System.Windows.Point;
using WpfApplication = System.Windows.Application;

namespace AIPM.Desktop.Converters;

/// <summary>bool → Visibility (Collapsed quando false).</summary>
public sealed class BoolToVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is true ? Visibility.Visible : Visibility.Collapsed;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is Visibility.Visible;
}

/// <summary>bool → Visibility invertida (Visible quando false).</summary>
public sealed class InverseBoolToVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is true ? Visibility.Collapsed : Visibility.Visible;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is not Visibility.Visible;
}

/// <summary>
/// bool → cor do tema (verde-esmeralda quando true, vermelho quando false).
/// Usa as mesmas cores dos brushes de sucesso/perigo para o indicador não
/// destoar do resto da interface.
/// </summary>
public sealed class BoolToColorConverter : IValueConverter
{
    private static readonly SolidColorBrush On = Freeze(System.Windows.Media.Color.FromRgb(0x2E, 0xD4, 0x7E));
    private static readonly SolidColorBrush Off = Freeze(System.Windows.Media.Color.FromRgb(0xFF, 0x5C, 0x6C));

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is true ? On : Off;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();

    private static SolidColorBrush Freeze(System.Windows.Media.Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }
}

/// <summary>bool → "Sim"/"Não" para as linhas de status da tela de Configurações.</summary>
public sealed class BoolToSimNaoConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is true ? "Sim" : "Não";

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>
/// Nome do provedor → selo (iniciais) do "logo" desenhado.
/// Conhecidos têm sigla fixa; qualquer outro usa as iniciais das palavras.
/// </summary>
public sealed class ProviderInitialsConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        ProviderBrand.Initials(value as string);

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>Nome do provedor → gradiente da marca, usado no selo do logo.</summary>
public sealed class ProviderBrandBrushConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        ProviderBrand.Brush(value as string);

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>
/// Identidade visual de cada provedor sem depender de arquivo de imagem:
/// sigla + gradiente derivados do nome. Um provedor novo (URL qualquer)
/// continua ganhando um selo legível em vez de ficar sem logo.
/// </summary>
public static class ProviderBrand
{
    public static string Initials(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "··";
        var trimmed = name.Trim();

        var words = trimmed.Split(new[] { ' ', '-', '_', '.' }, StringSplitOptions.RemoveEmptyEntries);
        if (words.Length >= 2) return string.Concat(words[0][0], words[1][0]).ToUpperInvariant();
        return trimmed.Length >= 2 ? trimmed[..2].ToUpperInvariant() : trimmed.ToUpperInvariant();
    }

    /// <summary>
    /// Gradiente do selo do provedor. Um só para todos: o código não sabe cor de
    /// marca nenhuma, então trocar a cor em Theme.xaml muda tudo de uma vez.
    /// </summary>
    public static MediaBrush Brush(string? name)
    {
        if (WpfApplication.Current?.TryFindResource("BrandGenericBrush") is MediaBrush brush) return brush;

        var fallback = new LinearGradientBrush(MediaColor.FromRgb(0x4C, 0x7D, 0xFF), MediaColor.FromRgb(0x7A, 0x5C, 0xFF),
                                               new MediaPoint(0, 0), new MediaPoint(1, 1));
        fallback.Freeze();
        return fallback;
    }
}
