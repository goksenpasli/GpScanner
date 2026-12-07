using System.Linq;
using System.Windows;

namespace GpScanner;

public class WindowService : IWindowService
{
    public Window GetActiveWindow()
    {
        return Application.Current?.Windows?.OfType<Window>()?.SingleOrDefault(x => x.IsActive);
    }

    public Window GetFirstWindow()
    {
        return Application.Current?.Windows?.OfType<Window>()?.FirstOrDefault();
    }

    public T GetFirstWindow<T>() where T : Window
    {
        return Application.Current?.Windows?.OfType<T>()?.FirstOrDefault();
    }

    public Window GetLastWindow()
    {
        return Application.Current?.Windows?.OfType<Window>()?.LastOrDefault();
    }
}
