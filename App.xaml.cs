using System.Windows;

namespace CleanEverything;

public partial class App : Application
{
    public App()
    {
        // Une erreur imprévue est dite à l'utilisateur au lieu de fermer la fenêtre sans un mot.
        DispatcherUnhandledException += (_, e) =>
        {
            var quoi = e.Exception.Message.Trim() is { Length: > 0 } message ? message : e.Exception.GetType().Name;
            MessageBox.Show(
                $"Une erreur inattendue s'est produite.\n\n{quoi}\n\nVous pouvez continuer ou relancer l'application.",
                "Clean Everything", MessageBoxButton.OK, MessageBoxImage.Warning);
            e.Handled = true;
        };
    }
}
