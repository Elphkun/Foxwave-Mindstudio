using NAudio.MediaFoundation;

namespace MindStudio.App;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        // A safety net: an unexpected error shows a friendly message and is written to a log, instead of closing
        // the app. (Under the Visual Studio debugger, VS still stops on it first; Ctrl+F5 runs without that.)
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) => OnUiError(e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            // A background thread failed; .NET ends the process after this, so log it and say so.
            if (e.ExceptionObject is Exception ex)
            {
                string log = AppLog.Error(ex, "Unhandled error on a background thread (the app had to close)");
                try
                {
                    MessageBox.Show($"Mind Studio ran into a problem it couldn't recover from and has to close.\n\n{ex.Message}\n\nThe details were saved to:\n{log}",
                        "Mind Studio", MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
                catch (Exception) { }
            }
        };
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            AppLog.Error(e.Exception, "Unobserved background task error");
            e.SetObserved(); // logged; nothing on screen depends on it
        };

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

    private static bool _showingError;

    /// <summary>An error on the UI thread: log it and offer to carry on.</summary>
    private static void OnUiError(Exception ex)
    {
        string log = AppLog.Error(ex, "Unhandled error on the UI thread");
        if (_showingError) return; // don't stack dialogs if errors repeat while one is open
        _showingError = true;
        try
        {
            var page = new TaskDialogPage
            {
                Caption = "Mind Studio",
                Heading = "Something went wrong",
                Text = $"{ex.Message}\n\nYou can usually carry on. If it keeps happening, the details are in:\n{log}",
                Icon = TaskDialogIcon.Warning,
                Buttons = { new TaskDialogButton("Continue"), new TaskDialogButton("Quit") },
                DefaultButton = null,
            };
            var result = TaskDialog.ShowDialog(page);
            if (result.Text == "Quit") Application.Exit();
        }
        catch (Exception)
        {
            // If even the dialog fails, fall back to a plain message box.
            try
            {
                if (MessageBox.Show($"Something went wrong:\n{ex.Message}\n\nDetails: {log}\n\nCarry on?", "Mind Studio",
                        MessageBoxButtons.YesNo, MessageBoxIcon.Warning) == DialogResult.No)
                    Application.Exit();
            }
            catch (Exception) { }
        }
        finally { _showingError = false; }
    }
}
