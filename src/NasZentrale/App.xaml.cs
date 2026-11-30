using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using NasZentrale.Services;
using NasZentrale.Views;
using Wpf.Ui.Appearance;

namespace NasZentrale;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        ApplyTheme(AppSettings.Load().Theme);
        // Windows wechselt hell/dunkel → Bibliothek setzt Systemakzent neu, danach wieder unsere Farben.
        ApplicationThemeManager.Changed += (theme, _) => ApplyReadableColors(theme);
        DispatcherUnhandledException += OnUnhandledException;
        ShowLogin();
    }

    /// <summary>Anmeldefenster zeigen; nach erfolgreicher Anmeldung das Hauptfenster.</summary>
    public void ShowLogin()
    {
        var login = new LoginWindow();
        MainWindow = login;
        login.Closed += (_, _) =>
        {
            if (login.Session == null)
            {
                Shutdown();
                return;
            }
            Session.Current = login.Session;
            var main = new MainWindow();
            MainWindow = main;
            main.Closed += async (_, _) =>
            {
                await Session.Current.CloseAsync();
                if (main.LogoutRequested) ShowLogin(); else Shutdown();
            };
            main.Show();
        };
        login.Show();
    }

    /// <summary>„System“ (wie Windows), „Light“ oder „Dark“.</summary>
    public static string ThemeMode { get; private set; } = "System";

    /// <summary>Darstellung umschalten. Bei „Wie Windows“ folgt das Programm später automatisch der Windows-Einstellung.</summary>
    public static void ApplyTheme(string mode)
    {
        ThemeMode = mode is "Light" or "Dark" ? mode : "System";
        try
        {
            ApplyThemeCore(Wpf.Ui.Controls.WindowBackdropType.Mica);
        }
        catch (Exception)
        {
            // Mica gibt es nicht überall (Windows 10, Remote-Desktop) – dann ohne Hintergrundeffekt.
            try { ApplyThemeCore(Wpf.Ui.Controls.WindowBackdropType.None); } catch (Exception) { /* Farben sind trotzdem gesetzt */ }
        }
        ApplyReadableColors(ApplicationThemeManager.GetAppTheme());

        foreach (Window w in Current.Windows) WatchTheme(w);
    }

    private static void ApplyThemeCore(Wpf.Ui.Controls.WindowBackdropType backdrop)
    {
        switch (ThemeMode)
        {
            case "Light":
                ApplicationThemeManager.Apply(ApplicationTheme.Light, backdrop, false);
                break;
            case "Dark":
                ApplicationThemeManager.Apply(ApplicationTheme.Dark, backdrop, false);
                break;
            default:
                ApplicationThemeManager.ApplySystemTheme(false);
                break;
        }
    }

    /// <summary>Nur bei „Wie Windows“ auf Wechsel der Windows-Einstellung reagieren.</summary>
    public static void WatchTheme(Window window)
    {
        if (!window.IsLoaded) return;
        try
        {
            if (ThemeMode == "System") SystemThemeWatcher.Watch(window);
            else SystemThemeWatcher.UnWatch(window);
        }
        catch (Exception) { /* ohne automatischen Wechsel weiterarbeiten */ }
    }

    /// <summary>
    /// Farben mit ausreichendem Kontrast (mind. 4,5:1) in Hell und Dunkel:
    /// feste Akzentfarben nach Windows-11-Standard (die aus der Windows-Akzentfarbe abgeleiteten Töne sind bei
    /// dunklen Akzenten im dunklen Modus zu dunkel) und ein kräftigeres Grau für Hinweistexte.
    /// </summary>
    private static void ApplyReadableColors(ApplicationTheme theme)
    {
        static Color C(string hex) => (Color)ColorConverter.ConvertFromString(hex);
        var dark = theme == ApplicationTheme.Dark;
        if (dark)
            ApplicationAccentColorManager.Apply(C("#0078D4"), C("#60CDFF"), C("#60CDFF"), C("#99EBFF"));
        else
            ApplicationAccentColorManager.Apply(C("#0078D4"), C("#005FB8"), C("#004C87"), C("#003E92"));
        Current.Resources["HintBrush"] = new SolidColorBrush(dark ? C("#C8C8C8") : C("#5C5C5C"));
        // Platzhalter in Eingabefeldern deutlich als Platzhalter erkennbar, aber lesbar.
        var placeholder = new SolidColorBrush(dark ? C("#9E9E9E") : C("#6E6E6E"));
        Current.Resources["TextControlPlaceholderForeground"] = placeholder;
        Current.Resources["TextPlaceholderColorBrush"] = placeholder;
    }

    private void OnUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        e.Handled = true;
        Ui.ShowError("Unerwarteter Fehler", e.Exception);
    }
}
