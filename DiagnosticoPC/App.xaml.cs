using System.IO;
using System.Windows;
using DiagnosticoPC.Core;
using DiagnosticoPC.Tests;

namespace DiagnosticoPC;

public partial class App : Application
{
    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // Modo sem janela: DiagnosticoPC.exe --relatorio "C:\caminho\relatorio.html"
        int idx = Array.FindIndex(e.Args, a => a.Equals("--relatorio", StringComparison.OrdinalIgnoreCase));
        if (idx >= 0 && idx + 1 < e.Args.Length)
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            int code = 0;
            try
            {
                var tests = Runner.Plan(new RunOptions { Disks = DiskInfo.ListAll(), Integrity = false });
                await Runner.RunAllAsync(tests, null, CancellationToken.None);
                var results = tests.Select(t => t.Result).ToList();
                File.WriteAllText(e.Args[idx + 1], Runner.BuildHtml(results));
                code = Runner.Overall(results) switch { TestStatus.Error => 2, TestStatus.Warning => 1, _ => 0 };
            }
            catch (Exception ex)
            {
                File.WriteAllText(e.Args[idx + 1] + ".erro.txt", ex.ToString());
                code = 3;
            }
            Shutdown(code);
            return;
        }

        new MainWindow().Show();
    }
}
