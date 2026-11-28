using NAudio.MediaFoundation;

namespace MindStudio.App;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        ApplicationConfiguration.Initialize();
        MediaFoundationApi.Startup(); // Windows' built-in codecs: MP3/M4A reading and MP3 export
        try
        {
            Application.Run(new MainForm());
        }
        finally
        {
            MediaFoundationApi.Shutdown();
        }
    }
}
