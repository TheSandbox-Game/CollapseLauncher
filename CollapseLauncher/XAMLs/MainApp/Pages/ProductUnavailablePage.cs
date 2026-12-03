using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System.Globalization;

namespace CollapseLauncher.Pages;

public sealed partial class ProductUnavailablePage : Page
{
    public ProductUnavailablePage()
    {
        bool russian = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "ru";
        Content = new InfoBar
        {
            Margin = new Thickness(24),
            MaxWidth = 540,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            IsOpen = true,
            IsClosable = false,
            Severity = InfoBarSeverity.Warning,
            Title = russian ? "Игровой компонент TheSandbox недоступен" : "TheSandbox game component is unavailable",
            Message = russian
                ? "Установите лаунчер заново из официального комплекта TheSandbox."
                : "Reinstall the launcher from the official TheSandbox package."
        };
    }
}
