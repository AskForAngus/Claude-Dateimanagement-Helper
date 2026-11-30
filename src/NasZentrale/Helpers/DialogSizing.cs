using System.Windows;

namespace NasZentrale.Helpers;

/// <summary>
/// Passt die Fensterhöhe an den Inhalt an. „SizeToContent“ rechnet bei Fenstern ohne klassische Titelleiste
/// den Rahmen doppelt – daher wird hier selbst gemessen. Außerdem bleibt jedes Fenster vollständig auf dem
/// Bildschirm, damit die Knöpfe auch auf kleinen Laptop-Bildschirmen erreichbar sind (der Inhalt scrollt dann).
/// </summary>
public static class DialogSizing
{
    public static void Attach(Window window)
    {
        window.Loaded += (_, _) => Fit(window);
    }

    /// <summary>Nur auf den Bildschirm begrenzen (für Fenster mit fester Größe).</summary>
    public static void AttachScreenLimit(Window window)
    {
        window.Loaded += (_, _) => KeepOnScreen(window);
    }

    public static void Fit(Window window)
    {
        if (window.Content is not FrameworkElement content || window.ActualWidth <= 0) return;
        window.SizeToContent = SizeToContent.Manual;
        window.UpdateLayout();

        double height;
        var scroller = LogicalTreeHelper.GetChildren(content).OfType<System.Windows.Controls.ScrollViewer>().FirstOrDefault();
        if (scroller is { ViewportHeight: > 0, Content: FrameworkElement inner })
        {
            // Genau so viel größer/kleiner, wie der scrollbare Inhalt wirklich braucht.
            inner.Measure(new Size(scroller.ViewportWidth, double.PositiveInfinity));
            height = window.ActualHeight + (inner.DesiredSize.Height - scroller.ViewportHeight);
        }
        else
        {
            content.Measure(new Size(window.ActualWidth, double.PositiveInfinity));
            height = content.DesiredSize.Height + 2;
        }
        height = Math.Ceiling(height);
        if (!double.IsNaN(window.MaxHeight) && height > window.MaxHeight) height = window.MaxHeight;
        // Der Fensterstil der Bibliothek gibt eine Mindesthöhe vor – für kurze Dialoge zu groß.
        if (window.MinHeight > height) window.MinHeight = 0;
        if (Math.Abs(height - window.ActualHeight) > 0.5) window.Height = height;
        KeepOnScreen(window);
    }

    public static void KeepOnScreen(Window window)
    {
        var area = SystemParameters.WorkArea;
        var maxHeight = area.Height - 16;
        var maxWidth = area.Width - 16;
        if (window.SizeToContent != SizeToContent.Manual) window.SizeToContent = SizeToContent.Manual;
        if (window.ActualHeight > maxHeight || window.Height > maxHeight) window.Height = maxHeight;
        if (window.ActualWidth > maxWidth || window.Width > maxWidth) window.Width = maxWidth;
        var height = double.IsNaN(window.Height) ? window.ActualHeight : window.Height;
        var width = double.IsNaN(window.Width) ? window.ActualWidth : window.Width;
        if (window.Top + height > area.Bottom) window.Top = Math.Max(area.Top, area.Bottom - height - 8);
        if (window.Top < area.Top) window.Top = area.Top;
        if (window.Left + width > area.Right) window.Left = Math.Max(area.Left, area.Right - width - 8);
        if (window.Left < area.Left) window.Left = area.Left;
    }
}
