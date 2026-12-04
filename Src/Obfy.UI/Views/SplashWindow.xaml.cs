using System.Windows;
using Obfy.App.Features.App;

namespace Obfy.UI.Views;

/// <summary>
/// The borderless launch window shown while Obfy starts, before the page is ready. It is shown by
/// <see cref="Services.ApplicationHostService"/> just before the shell preloads, and closed once the shell reveals
/// (ready, timeout or WebView failure all go through <see cref="ShellWindow.Reveal"/>, which calls <see cref="CloseOnce"/>).
/// </summary>
public partial class SplashWindow : Window
{
    private bool _closed;

    public SplashWindow()
    {
        InitializeComponent();
        VersionText.Text = ProductVersion.Current;
    }

    /// <summary>Closes the splash at most once. Safe to call from <see cref="ShellWindow.Reveal"/> however it is reached.</summary>
    public void CloseOnce()
    {
        if (_closed)
            return;

        _closed = true;
        Close();
    }
}
