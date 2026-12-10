using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Media;
using DiagnosticoPC.Core;
using DiagnosticoPC.Tests;
using Microsoft.Win32;

namespace DiagnosticoPC;

public partial class MainWindow : Window
{
    private readonly ObservableCollection<TestResult> _results = new();
    private List<DiskInfo> _disks = new();
    private CancellationTokenSource? _cts;
    private readonly bool _isAdmin = Env.IsAdmin();

    public MainWindow()
    {
        InitializeComponent();
        ResultsList.ItemsSource = _results;
        MachineText.Text = $"{Environment.MachineName} · {Environment.UserName}";

        var c = _isAdmin ? Hex("#3FB950") : Hex("#D29922");
        AdminBadge.Background = new SolidColorBrush(Color.FromArgb(0x22, c.R, c.G, c.B));
        AdminBadge.BorderBrush = new SolidColorBrush(Color.FromArgb(0x66, c.R, c.G, c.B));
        AdminDot.Fill = new SolidColorBrush(c);
        AdminText.Foreground = new SolidColorBrush(c);
        AdminText.Text = _isAdmin ? "Executando como administrador" : "Sem permissão de administrador: alguns testes ficam limitados";

        SourceInitialized += (_, _) => DarkTitleBar();
        Loaded += async (_, _) => await LoadDisksAsync();
    }

    private static Color Hex(string s) => (Color)ColorConverter.ConvertFromString(s);

    [System.Runtime.InteropServices.DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    /// <summary>Deixa a barra de título escura, combinando com o resto da janela (Windows 10 20H1+ e 11).</summary>
    private void DarkTitleBar()
    {
        try
        {
            var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            int on = 1;
            DwmSetWindowAttribute(hwnd, 20, ref on, sizeof(int));            // DWMWA_USE_IMMERSIVE_DARK_MODE
            int caption = 0x00221B16;                                          // COLORREF (BGR) de #161B22
            DwmSetWindowAttribute(hwnd, 35, ref caption, sizeof(int));       // DWMWA_CAPTION_COLOR (Windows 11)
        }
        catch { }
    }

    private async Task LoadDisksAsync()
    {
        DiskList.ItemsSource = null;
        NoDisksText.Text = "Procurando discos...";
        NoDisksText.Visibility = Visibility.Visible;
        _disks = await Task.Run(DiskInfo.ListAll);
        DiskList.ItemsSource = _disks;
        NoDisksText.Text = "Nenhum disco encontrado.";
        NoDisksText.Visibility = _disks.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void RefreshDisks_Click(object sender, RoutedEventArgs e) => await LoadDisksAsync();

    private async void Run_Click(object sender, RoutedEventArgs e)
    {
        var options = new RunOptions
        {
            System = ChkSystem.IsChecked == true,
            Memory = ChkMemory.IsChecked == true,
            MemoryMode = MemDeep.IsChecked == true ? MemoryMode.Intensivo : MemNormal.IsChecked == true ? MemoryMode.Normal : MemoryMode.Rapido,
            Disks = ChkDisk.IsChecked == true ? _disks.Where(d => d.IsSelected).ToList() : new(),
            DiskMode = DiskFull.IsChecked == true ? DiskScanMode.Completa
                     : DiskDeep.IsChecked == true ? DiskScanMode.Aprofundada : DiskScanMode.Rapida,
            Cpu = ChkCpu.IsChecked == true,
            Security = ChkSecurity.IsChecked == true,
            MemoryConfig = ChkMemConfig.IsChecked == true,
            Gpu = ChkGpu.IsChecked == true,
            Network = ChkNetwork.IsChecked == true,
            Whea = ChkWhea.IsChecked == true,
            Battery = ChkBattery.IsChecked == true,
            Drivers = ChkDrivers.IsChecked == true,
            Integrity = ChkIntegrity.IsChecked == true,
            IntegrityMode = IntFull.IsChecked == true ? IntegrityMode.Completo : IntegrityMode.Rapido,
        };

        if (ChkDisk.IsChecked == true && options.Disks.Count == 0 && _disks.Count > 0)
        {
            MessageBox.Show(this, "Marque pelo menos um disco para verificar (ou desmarque a opção \"Discos\").",
                "Diagnóstico do PC", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (options.DiskMode == DiskScanMode.Completa && options.Disks.Count > 0)
        {
            // Estimativa grosseira: HD ~100 MB/s, SSD ~350 MB/s
            double seconds = options.Disks.Sum(d => d.Size / 1048576.0 / (d.IsSsd ? 350 : 100));
            var est = TimeSpan.FromSeconds(seconds);
            string estText = est.TotalHours >= 1 ? $"{(int)est.TotalHours}h{est.Minutes:00}min" : $"{Math.Max(1, (int)est.TotalMinutes)} min";
            string total = Fmt.Bytes(options.Disks.Sum(d => (double)d.Size));
            var answer = MessageBox.Show(this,
                $"A leitura completa vai ler {total} ({options.Disks.Count} disco(s)).\n\n" +
                $"Tempo estimado: cerca de {estText}.\n\n" +
                "Ela só lê os dados (nada é apagado), mas força bastante o disco. Se algum disco já mostrou " +
                "aviso de falha, faça backup antes.\n\nDeseja continuar?",
                "Leitura completa do disco", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (answer != MessageBoxResult.Yes) return;
        }

        var tests = Runner.Plan(options);
        if (tests.Count == 0)
        {
            MessageBox.Show(this, "Escolha pelo menos um teste.", "Diagnóstico do PC", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        _results.Clear();
        foreach (var t in tests) _results.Add(t.Result);

        SetRunning(true);
        _cts = new CancellationTokenSource();
        var sw = Stopwatch.StartNew();

        // Porcentagem geral = testes concluídos + andamento do teste atual
        int current = 0;
        void UpdateOverall()
        {
            double pct = 100.0 * (current + tests[current].Result.Progress / 100.0) / tests.Count;
            OverallProgress.Value = pct;
            OverallPercent.Text = $"{pct:0}%";
        }
        System.ComponentModel.PropertyChangedEventHandler onProgress = (_, a) =>
        {
            if (a.PropertyName == nameof(TestResult.Progress)) TestResult.Ui(UpdateOverall);
        };

        await Runner.RunAllAsync(tests, i =>
        {
            tests[current].Result.PropertyChanged -= onProgress;
            current = i;
            tests[i].Result.PropertyChanged += onProgress;
            SummaryTitle.Text = $"Executando teste {i + 1} de {tests.Count}...";
            SummaryText.Text = tests[i].Result.Title;
            UpdateOverall();
        }, _cts.Token);

        tests[current].Result.PropertyChanged -= onProgress;
        sw.Stop();
        bool cancelled = _cts.IsCancellationRequested;
        _cts.Dispose();
        _cts = null;
        SetRunning(false);
        ShowSummary(cancelled, sw.Elapsed);

        var repair = _results.FirstOrDefault(r => r.RepairAvailable);
        if (!cancelled && repair != null) OfferWindowsRepair(repair);
    }

    /// <summary>Pergunta se o usuário quer abrir o terminal e executar o reparo do Windows.</summary>
    private void OfferWindowsRepair(TestResult r)
    {
        var answer = MessageBox.Show(this,
            "Foram encontrados arquivos do Windows corrompidos que podem ser reparados.\n\n" +
            "Deseja abrir o terminal e executar o reparo agora?\n\n" +
            "Serão executados dois comandos, um após o outro:\n" +
            "  1. DISM /Online /Cleanup-Image /RestoreHealth  (baixa os arquivos bons do Windows Update)\n" +
            "  2. sfc /scannow  (substitui os arquivos corrompidos)\n\n" +
            "Leva de 15 a 30 minutos e precisa de internet. Não desligue o PC até terminar.",
            "Reparar o Windows", MessageBoxButton.YesNo, MessageBoxImage.Question);

        if (answer != MessageBoxResult.Yes)
        {
            r.Info("Reparo não executado. Rode o diagnóstico de integridade novamente quando quiser reparar.");
            return;
        }

        try
        {
            string script =
                "title Reparo do Windows" +
                " & echo ===== Passo 1 de 2: DISM RestoreHealth =====" +
                " & DISM /Online /Cleanup-Image /RestoreHealth" +
                " & echo. & echo ===== Passo 2 de 2: sfc /scannow =====" +
                " & sfc /scannow" +
                " & echo. & echo ===== Reparo concluido. Reinicie o computador. =====";
            Process.Start(new ProcessStartInfo("cmd.exe", $"/k \"{script}\"")
            {
                UseShellExecute = true,
                Verb = "runas", // garante permissão de administrador
            });
            r.Info("Reparo iniciado em uma janela do terminal. Ao terminar, reinicie o computador.");
        }
        catch (System.ComponentModel.Win32Exception)
        {
            r.Info("O reparo foi cancelado (permissão de administrador negada).");
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Não foi possível abrir o terminal:\n{ex.Message}", "Reparar o Windows",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void ShowSummary(bool cancelled, TimeSpan elapsed)
    {
        var overall = Runner.Overall(_results);
        int errors = _results.Count(r => r.Status == TestStatus.Error);
        int warnings = _results.Count(r => r.Status == TestStatus.Warning);
        int ok = _results.Count(r => r.Status == TestStatus.Ok);

        var plan = Runner.ActionPlan(_results);
        int urgent = plan.Count(t => t.Priority == TestStatus.Error);

        SummaryTitle.Text = cancelled ? "Diagnóstico cancelado" : Runner.OverallTitle(overall);
        SummaryText.Text = cancelled ? "Os testes que não chegaram a rodar aparecem como cancelados."
            : plan.Count == 0 ? "Nenhuma ação necessária."
            : urgent > 0 ? (urgent == 1 ? "Há 1 ação urgente." : $"Há {urgent} ações urgentes.") + " Veja o quadro \"O que fazer\" logo abaixo."
            : (plan.Count == 1 ? "Há 1 recomendação." : $"Há {plan.Count} recomendações.") + " Veja o quadro \"O que fazer\" logo abaixo.";
        CountOk.Text = $"{ok} ok";
        CountWarn.Text = $"{warnings} com atenção";
        CountErr.Text = $"{errors} com problema";
        ElapsedText.Text = $"concluído em {(elapsed.TotalHours >= 1 ? elapsed.ToString(@"h\:mm\:ss") : elapsed.ToString(@"mm\:ss"))}";
        CountersRow.Visibility = Visibility.Visible;

        SummaryIcon.Text = cancelled ? StatusStyle.Mark(TestStatus.Info) : StatusStyle.Mark(overall);
        var color = Hex(StatusStyle.Color(cancelled ? TestStatus.Skipped : overall));
        SummaryIcon.Foreground = new SolidColorBrush(color);
        SummaryHalo.Fill = new SolidColorBrush(color);
        SummaryBanner.BorderBrush = new SolidColorBrush(Color.FromArgb(0x99, color.R, color.G, color.B));

        TodoList.ItemsSource = plan;
        TodoEmpty.Visibility = plan.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        TodoCount.Text = plan.Count == 0 ? "" : $"{plan.Count} {(plan.Count == 1 ? "item" : "itens")}" + (urgent > 0 ? $" · {urgent} {(urgent == 1 ? "urgente" : "urgentes")}" : "");
        TodoPanel.Visibility = Visibility.Visible;
        ResultsScroll.ScrollToTop();
    }

    private void SetRunning(bool running)
    {
        RunButton.Visibility = running ? Visibility.Collapsed : Visibility.Visible;
        CancelButton.Visibility = running ? Visibility.Visible : Visibility.Collapsed;
        OptionsPanel.IsEnabled = !running;
        ExportButton.IsEnabled = !running && _results.Count > 0;
        OverallRow.Visibility = running ? Visibility.Visible : Visibility.Collapsed;
        if (running)
        {
            EmptyState.Visibility = Visibility.Collapsed;
            DetailsHeader.Visibility = Visibility.Visible;
            TodoPanel.Visibility = Visibility.Collapsed;
            CountersRow.Visibility = Visibility.Collapsed;
            SummaryIcon.Text = "";
            var purple = Hex("#A371F7");
            SummaryIcon.Foreground = new SolidColorBrush(purple);
            SummaryHalo.Fill = new SolidColorBrush(purple);
            SummaryBanner.BorderBrush = (Brush)FindResource("Line");
        }
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        _cts?.Cancel();
        SummaryTitle.Text = "Cancelando...";
    }

    private void Export_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new SaveFileDialog
        {
            Title = "Salvar relatório",
            Filter = "Página HTML (*.html)|*.html",
            FileName = $"Diagnostico-{Environment.MachineName}-{DateTime.Now:yyyy-MM-dd_HH-mm}.html",
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.Desktop),
        };
        if (dlg.ShowDialog(this) != true) return;

        try
        {
            File.WriteAllText(dlg.FileName, Runner.BuildHtml(_results.ToList()));
            Process.Start(new ProcessStartInfo(dlg.FileName) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Não foi possível salvar o relatório:\n{ex.Message}", "Diagnóstico do PC",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void Mdsched_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo("mdsched.exe") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Não foi possível abrir o Diagnóstico de Memória do Windows:\n{ex.Message}",
                "Diagnóstico do PC", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        _cts?.Cancel();
        base.OnClosing(e);
    }
}
