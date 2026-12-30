using System.Windows;

namespace SoundDeck;

public partial class App : Application
{
    private Mutex? _single;

    protected override void OnStartup(StartupEventArgs e)
    {
        // Two copies would send the mic to the call twice.
        _single = new Mutex(true, "SoundDeck.SingleInstance", out bool first);
        if (!first)
        {
            MessageBox.Show("SoundDeck is already running.", "SoundDeck");
            Shutdown();
            return;
        }
        base.OnStartup(e);
    }
}
