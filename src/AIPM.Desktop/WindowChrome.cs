using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace AIPM.Desktop;

/// <summary>
/// Barra de título escura do Windows 10 1809+. Fica num lugar só porque toda janela
/// do app precisa dela: a janela secundária ("Trocar API") abria com a barra clara
/// no meio de uma interface escura.
/// </summary>
public static class WindowChrome
{
    private const int DwmwaUseImmersiveDarkMode = 20;

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    /// <summary>Em Windows antigo a chamada falha e a barra fica clara — é cosmético.</summary>
    public static void ApplyDarkTitleBar(Window window)
    {
        var handle = new WindowInteropHelper(window).Handle;
        if (handle == IntPtr.Zero) return;
        try
        {
            var enabled = 1;
            DwmSetWindowAttribute(handle, DwmwaUseImmersiveDarkMode, ref enabled, sizeof(int));
        }
        catch (DllNotFoundException) { }
        catch (EntryPointNotFoundException) { }
    }
}
