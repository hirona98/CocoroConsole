using System;
using System.Threading;
using System.Windows.Threading;

namespace CocoroConsole
{
    internal static class Program
    {
        [STAThread]
        public static int Main()
        {
            // 最初のプロセスがイベントを保持し、後続の起動は画面表示を通知する。
            using var showWindow = new EventWaitHandle(
                false, EventResetMode.AutoReset, @"Local\CocoroConsole.ShowWindow", out bool isFirstInstance);
            if (!isFirstInstance)
            {
                showWindow.Set();
                return 0;
            }

            var app = new App();
            app.InitializeComponent();
            var registration = ThreadPool.RegisterWaitForSingleObject(
                showWindow,
                (_, _) => app.Dispatcher.InvokeAsync(app.ShowMainWindow, DispatcherPriority.Background),
                null,
                Timeout.Infinite,
                executeOnlyOnce: false);

            try
            {
                return app.Run();
            }
            finally
            {
                registration.Unregister(null);
            }
        }
    }
}
