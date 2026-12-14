using System.Globalization;
using System.Windows;
using System.Windows.Markup;
using WhisperStt.Desktop.Services;

namespace WhisperStt.Desktop;

public partial class App : Application
{
    // The app is English-only: run it in English even on a Windows set to another language,
    // so built-in text (text box menus, number and date formats, framework messages) matches.
    static App()
    {
        var english = CultureInfo.GetCultureInfo("en-US");
        CultureInfo.DefaultThreadCurrentCulture = english;
        CultureInfo.DefaultThreadCurrentUICulture = english;
        CultureInfo.CurrentCulture = english;
        CultureInfo.CurrentUICulture = english;
        FrameworkElement.LanguageProperty.OverrideMetadata(typeof(FrameworkElement),
            new FrameworkPropertyMetadata(XmlLanguage.GetLanguage(english.IetfLanguageTag)));
    }

    // Start in the theme chosen last time, before the window is created.
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        // Anything unexpected goes to the error log, so a user can send it (see ErrorLog).
        DispatcherUnhandledException += (_, args) => ErrorLog.Write("Unexpected error", args.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, args) => ErrorLog.Write("Unexpected error (background)", args.ExceptionObject as Exception);
        System.Threading.Tasks.TaskScheduler.UnobservedTaskException += (_, args) => ErrorLog.Write("Unexpected error (task)", args.Exception);
        ThemeManager.Apply(ThemeManager.Parse(StateStore.Load().Theme));
        // When WalkTalk started and closed, so a problem (a lost sign-in...) can be placed in time.
        ErrorLog.Note($"WalkTalk {typeof(App).Assembly.GetName().Version} started");
        SessionEnding += (_, args) =>
        {
            ErrorLog.Note(args.ReasonSessionEnding == ReasonSessionEnding.Shutdown ? "Windows is shutting down" : "Windows is signing out");
            (MainWindow?.DataContext as ViewModels.MainViewModel)?.BeginClosing();
        };
    }

    protected override void OnExit(ExitEventArgs e)
    {
        ErrorLog.Note("WalkTalk closed");
        base.OnExit(e);
    }
}
