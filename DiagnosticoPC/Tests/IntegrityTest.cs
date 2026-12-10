using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using DiagnosticoPC.Core;

namespace DiagnosticoPC.Tests;

public enum IntegrityMode { Rapido, Completo }

public static class IntegrityTest
{
    private static readonly Regex Percent = new(@"(\d{1,3}(?:[.,]\d+)?)\s*%", RegexOptions.Compiled);

    public static void Run(TestResult r, IntegrityMode mode, bool isAdmin, CancellationToken ct)
    {
        if (!isAdmin)
        {
            r.Warn("É preciso executar o programa como administrador para verificar a integridade do Windows.",
                todo: "Execute o programa como administrador para verificar a integridade do Windows.");
            r.Finish();
            return;
        }

        if (mode == IntegrityMode.Rapido)
        {
            r.Info("Verificação rápida (CheckHealth): confere se o Windows já registrou algum dano nos arquivos do sistema.");
            r.Indeterminate = true;
            r.Summary = "Verificando...";
            Report(r, CheckHealth(ct), quick: true);
            r.Finish();
            return;
        }

        r.Info("Verificação completa (DISM ScanHealth): confere todos os arquivos do Windows. Pode levar de 5 a 30 minutos.");
        FullScan(r, ct);
        r.Finish();
    }

    private static void FullScan(TestResult r, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "dism.exe"),
            "/Online /Cleanup-Image /ScanHealth")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };

        var sw = Stopwatch.StartNew();
        double pct = -1;
        r.Indeterminate = true;

        using var p = Process.Start(psi)!;
        using var reg = ct.Register(() => { try { p.Kill(true); } catch { } });
        _ = p.StandardError.ReadToEndAsync();

        // O DISM desenha a barra de progresso com '\r', então lemos caractere a caractere.
        var reader = Task.Run(() =>
        {
            var line = new StringBuilder();
            int c;
            while ((c = p.StandardOutput.Read()) != -1)
            {
                if (c == '\r' || c == '\n')
                {
                    var m = Percent.Match(line.ToString());
                    if (m.Success &&
                        double.TryParse(m.Groups[1].Value.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var v))
                        pct = Math.Clamp(v, 0, 100);
                    line.Clear();
                }
                else line.Append((char)c);
            }
        });

        // Atualiza a tela a cada segundo com a porcentagem e o tempo decorrido
        while (!reader.Wait(1000))
        {
            if (pct >= 0)
            {
                r.Indeterminate = false;
                r.Progress = pct;
            }
            r.Summary = $"Verificando... {(pct >= 0 ? $"{pct:0.0}% · " : "")}{Elapsed(sw.Elapsed)} decorridos";
        }
        p.WaitForExit();
        ct.ThrowIfCancellationRequested();
        sw.Stop();

        r.Info($"Verificação concluída em {Elapsed(sw.Elapsed)} (código de saída do DISM: {p.ExitCode})");

        // O ScanHealth grava o resultado; o CheckHealth lê esse resultado de forma independente do idioma.
        var state = CheckHealth(ct);
        if (state == null && p.ExitCode != 0)
            r.Warn($"O DISM terminou com erro (código {p.ExitCode}). Tente novamente depois de reiniciar o PC.");
        else
            Report(r, state, quick: false);
    }

    private static string Elapsed(TimeSpan t) =>
        t.TotalHours >= 1 ? t.ToString(@"h\:mm\:ss") : t.ToString(@"m\:ss");

    private static string? CheckHealth(CancellationToken ct)
    {
        var psi = new ProcessStartInfo("powershell.exe",
            "-NoProfile -NonInteractive -ExecutionPolicy Bypass -Command \"(Repair-WindowsImage -Online -CheckHealth -ErrorAction Stop).ImageHealthState\"")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        using var p = Process.Start(psi)!;
        using var reg = ct.Register(() => { try { p.Kill(true); } catch { } });
        var output = p.StandardOutput.ReadToEndAsync();
        _ = p.StandardError.ReadToEndAsync();
        p.WaitForExit();
        ct.ThrowIfCancellationRequested();
        string s = output.Result.Trim();
        return s.Length > 0 ? s : null;
    }

    private static void Report(TestResult r, string? state, bool quick)
    {
        switch (state)
        {
            case var s when s?.Contains("NonRepairable") == true:
                r.Error("A imagem do Windows está danificada e NÃO pode ser reparada automaticamente. Considere reinstalar o Windows.",
                    todo: "Faça backup e reinstale o Windows: os arquivos do sistema estão danificados sem reparo possível.");
                break;
            case var s when s?.Contains("Repairable") == true:
                r.Warn("Foram encontrados arquivos do Windows corrompidos, mas que podem ser reparados.",
                    todo: "Repare o Windows (DISM + sfc /scannow): o programa oferece fazer isso ao final do diagnóstico.");
                r.RepairAvailable = true;
                break;
            case var s when s?.Contains("Healthy") == true:
                if (quick)
                {
                    r.Ok("Nenhum dano registrado nos arquivos do sistema do Windows");
                    r.Info("A verificação rápida não lê todos os arquivos. Para uma análise completa, use o modo Completo.");
                }
                else r.Ok("Os arquivos do sistema do Windows estão íntegros");
                break;
            default:
                r.Warn("Não foi possível obter o resultado da verificação.");
                break;
        }
    }
}
