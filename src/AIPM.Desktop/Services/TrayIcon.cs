using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace AIPM.Desktop.Services;

/// <summary>
/// Ícone na bandeja (tray) com menu Abrir/Sair.
///
/// Usa o mesmo <c>Assets\AIPM.ico</c> da janela e do executável, para o logo ser
/// o mesmo no atalho, na barra de título, na barra de tarefas e na bandeja. Se o
/// recurso não carregar, desenha um na hora — um <see cref="NotifyIcon"/> sem
/// ícone fica invisível e não haveria como reabrir nem encerrar o app.
/// </summary>
public sealed class TrayIcon : IDisposable
{
    private readonly NotifyIcon _icon;
    private readonly Icon _iconImage;

    public TrayIcon(Action openWindow)
    {
        _iconImage = CreateIcon();
        _icon = new NotifyIcon
        {
            Text = "AIPM — AI Provider Manager",
            Icon = _iconImage,
            Visible = true,
        };

        var menu = new ContextMenuStrip();
        menu.Items.Add("Abrir AIPM", null, (_, _) => openWindow());
        menu.Items.Add("-");
        // Sair de verdade: a janela só esconde no X, porque o gateway precisa
        // continuar servindo o Claude Code e o VS Code.
        menu.Items.Add("Sair", null, (_, _) => App.Quit());
        _icon.ContextMenuStrip = menu;
        _icon.DoubleClick += (_, _) => openWindow();
    }

    public void Dispose()
    {
        _icon.Visible = false;
        _icon.Dispose();
        _iconImage.Dispose();
    }

    /// <summary>Ícone do app carregado do recurso embutido, ou desenhado se faltar.</summary>
    private static Icon CreateIcon()
    {
        var resource = System.Windows.Application.GetResourceStream(
            new Uri("pack://application:,,,/Assets/AIPM.ico"))?.Stream;
        if (resource is not null)
        {
            using (resource)
            {
                return new Icon(resource, new Size(32, 32));
            }
        }

        return DrawIcon();
    }

    private static Icon DrawIcon()
    {
        using var bitmap = new Bitmap(32, 32);
        using (var graphics = Graphics.FromImage(bitmap))
        {
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            graphics.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
            graphics.Clear(Color.Transparent);

            using var path = RoundedRectangle(new Rectangle(1, 1, 30, 30), 9);
            using var gradient = new LinearGradientBrush(
                new Rectangle(0, 0, 32, 32),
                Color.FromArgb(0x4C, 0x7D, 0xFF),
                Color.FromArgb(0x7A, 0x5C, 0xFF),
                45f);
            graphics.FillPath(gradient, path);

            using var font = new Font("Segoe UI", 13f, FontStyle.Bold, GraphicsUnit.Pixel);
            using var format = new StringFormat
            {
                Alignment = StringAlignment.Center,
                LineAlignment = StringAlignment.Center,
            };
            graphics.DrawString("AI", font, Brushes.White, new RectangleF(0, 0, 32, 32), format);
        }

        var handle = bitmap.GetHicon();
        try { return (Icon)Icon.FromHandle(handle).Clone(); }
        finally { DestroyIcon(handle); }
    }

    private static GraphicsPath RoundedRectangle(Rectangle bounds, int radius)
    {
        var path = new GraphicsPath();
        var d = radius * 2;
        path.AddArc(bounds.X, bounds.Y, d, d, 180, 90);
        path.AddArc(bounds.Right - d, bounds.Y, d, d, 270, 90);
        path.AddArc(bounds.Right - d, bounds.Bottom - d, d, d, 0, 90);
        path.AddArc(bounds.X, bounds.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr handle);
}
