using System.Security.Principal;
using System.Text;
using System.Windows;
using Secret.Core;
using Secret.Windows;

namespace Secret.App;

public partial class App : Application
{
    private Mutex? instance;
    private EventWaitHandle? activate;
    private RegisteredWaitHandle? activationWait;
    private bool ownsInstance;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (e.Args.FirstOrDefault() == NativePreviewWorker.Argument)
        {
            Shutdown(NativePreviewWorker.Run(e.Args));
            return;
        }
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            string suffix = identity.User?.Value ?? throw new InvalidOperationException("无法识别当前 Windows 用户。");
            activate = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\Secret.Activate." + suffix);
            instance = new Mutex(false, @"Local\Secret.Instance." + suffix);
            try { ownsInstance = instance.WaitOne(0); }
            catch (AbandonedMutexException) { ownsInstance = true; }
            if (!ownsInstance)
            {
                activate.Set();
                Shutdown();
                return;
            }
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            var platform = new WindowsVaultPlatform(
#if DEBUG
                Environment.GetEnvironmentVariable("SECRET_TEST_STATE")
#endif
            );
            platform.RecoverStages();
            var window = new MainWindow(new VaultService(new NativeCrypto(), platform), platform);
            MainWindow = window;
            activationWait = ThreadPool.RegisterWaitForSingleObject(activate, (_, _) => Dispatcher.BeginInvoke(() =>
            {
                if (MainWindow is not { } current) return;
                if (current.WindowState == WindowState.Minimized) current.WindowState = WindowState.Normal;
                current.Activate();
            }), null, Timeout.Infinite, executeOnlyOnce: false);
            window.Show();
        }
        catch (Exception ex)
        {
            MessageBox.Show("Secret 无法启动。\n" + ex.Message, "Secret", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        activationWait?.Unregister(null);
        activate?.Dispose();
        if (ownsInstance) instance?.ReleaseMutex();
        instance?.Dispose();
        base.OnExit(e);
    }
}
