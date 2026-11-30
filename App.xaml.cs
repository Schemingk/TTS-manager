using System;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using TtsManager.Services;
using TtsManager.ViewModels;

namespace TtsManager
{
    public partial class App : Application
    {
        protected override async void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);

            for (int i = 0; i < e.Args.Length; i++)
            {
                if (e.Args[i].Equals("--self-test", StringComparison.OrdinalIgnoreCase))
                {
                    string reportPath = (i + 1 < e.Args.Length)
                        ? e.Args[i + 1]
                        : Path.Combine(Path.GetTempPath(), "tts-manager-selftest.txt");

                    int code = await SelfTestRunner.RunAsync(reportPath);
                    Shutdown(code);
                    return;
                }
            }

            var vm = new MainViewModel(autoInitialize: true);
            var win = new MainWindow
            {
                DataContext = vm
            };
            MainWindow = win;
            win.Show();
        }
    }
}
