using System.Diagnostics;
using System.Management;
using DiagnosticoPC.Core;
using Microsoft.Win32;

namespace DiagnosticoPC.Tests;

public static class SystemTest
{
    public static void Run(TestResult r, CancellationToken ct)
    {
        var os = Wmi.First(Wmi.Cim,
            "SELECT Caption, OSArchitecture, BuildNumber, LastBootUpTime, TotalVisibleMemorySize, FreePhysicalMemory FROM Win32_OperatingSystem");
        if (os != null)
        {
            r.Info($"{os.Str("Caption")} ({os.Str("OSArchitecture")}) — build {os.Str("BuildNumber")}");
            try
            {
                var boot = ManagementDateTimeConverter.ToDateTime(os.Str("LastBootUpTime"));
                var up = DateTime.Now - boot;
                string t = $"Ligado desde {boot:dd/MM/yyyy HH:mm} ({(int)up.TotalDays} dia(s) e {up.Hours} hora(s))";
                if (up.TotalDays > 14) r.Warn(t + ". Reiniciar de vez em quando ajuda a aplicar atualizações e liberar memória.",
                    todo: "Reinicie o computador (ele está ligado há muitos dias).");
                else r.Info(t);
            }
            catch { }

            ulong total = os.U64("TotalVisibleMemorySize") * 1024, free = os.U64("FreePhysicalMemory") * 1024;
            if (total > 0)
            {
                double used = 100.0 * (total - free) / total;
                string t = $"Uso de memória agora: {used:0}% ({Fmt.Bytes(total - free)} de {Fmt.Bytes(total)})";
                if (used > 90) r.Warn(t + ". Muito alto; feche programas ou considere mais RAM.",
                    todo: "Feche programas que não está usando; se a memória vive cheia, considere instalar mais RAM.");
                else r.Ok(t);
            }
        }
        r.Progress = 30;

        // Espaço na unidade do Windows
        try
        {
            var sys = new DriveInfo(Path.GetPathRoot(Environment.SystemDirectory)!);
            double pct = 100.0 * sys.AvailableFreeSpace / sys.TotalSize;
            string t = $"Unidade do Windows ({sys.Name.TrimEnd('\\')}): {Fmt.Bytes(sys.AvailableFreeSpace)} livres ({pct:0}%)";
            if (pct < 5) r.Error(t + ". Quase cheia, o Windows pode ficar instável.", todo: SpaceTodo(sys.Name));
            else if (pct < 10) r.Warn(t + ". Pouco espaço livre.", todo: SpaceTodo(sys.Name));
            else r.Ok(t);
        }
        catch { }

        if (RebootPending()) r.Warn("Há uma reinicialização pendente (atualizações aguardando para terminar de instalar).",
            todo: "Reinicie o computador para terminar de instalar as atualizações.");
        r.Progress = 50;

        // Desligamentos inesperados e telas azuis nos últimos 30 dias
        var power = Events.Query("System",
            "*[System[Provider[@Name='Microsoft-Windows-Kernel-Power'] and EventID=41 and " + Events.LastDays(30) + "]]", 200);
        if (power.Count == 0) r.Ok("Nenhum desligamento inesperado nos últimos 30 dias");
        else if (power.Count >= 3) r.Error($"{power.Count} desligamentos/reinícios inesperados nos últimos 30 dias (queda de energia, travamento ou superaquecimento).",
            todo: "Investigue os desligamentos inesperados: confira a fonte, a temperatura e use um nobreak/estabilizador.");
        else r.Warn($"{power.Count} desligamento(s) inesperado(s) nos últimos 30 dias",
            todo: "Se o PC desligou sozinho (sem queda de energia), confira a fonte e a temperatura; desligue sempre pelo menu Iniciar.");
        r.Progress = 70;

        var bsod = Events.Query("System",
            "*[System[Provider[@Name='Microsoft-Windows-WER-SystemErrorReporting'] and EventID=1001 and " + Events.LastDays(30) + "]]", 200);
        if (bsod.Count == 0) r.Ok("Nenhuma tela azul (BSOD) nos últimos 30 dias");
        else
        {
            r.Error($"{bsod.Count} tela(s) azul(is) (BSOD) nos últimos 30 dias",
                todo: "Investigue as telas azuis: atualize os drivers e faça o teste completo de memória do Windows.");
            foreach (var e in bsod.Take(3)) r.Info("  " + Events.Describe(e));
        }
        r.Progress = 85;

        var crashes = Events.Query("Application",
            "*[System[Provider[@Name='Application Error'] and EventID=1000 and " + Events.LastDays(7) + "]]", 500);
        if (crashes.Count > 20) r.Warn($"{crashes.Count} programas travaram/fecharam com erro nos últimos 7 dias",
            todo: "Muitos programas estão travando: atualize-os e verifique se há vírus.");
        else r.Info($"{crashes.Count} travamento(s) de programas nos últimos 7 dias");

        r.Finish();
    }

    private static string SpaceTodo(string drive) =>
        $"Libere espaço na unidade do Windows ({drive.TrimEnd('\\')}): apague arquivos ou use a Limpeza de Disco.";

    private static bool RebootPending()
    {
        try
        {
            var lm = Registry.LocalMachine;
            if (lm.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\RebootPending") != null) return true;
            if (lm.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update\RebootRequired") != null) return true;
        }
        catch { }
        return false;
    }
}

public static class CpuTest
{
    private const int StressSeconds = 15;

    public static void Run(TestResult r, CancellationToken ct)
    {
        var p = Wmi.First(Wmi.Cim,
            "SELECT Name, NumberOfCores, NumberOfLogicalProcessors, MaxClockSpeed, LoadPercentage FROM Win32_Processor");
        if (p != null)
        {
            r.Info($"{p.Str("Name")}");
            r.Info($"{p.Str("NumberOfCores")} núcleos / {p.Str("NumberOfLogicalProcessors")} threads — até {p.U64("MaxClockSpeed") / 1000.0:0.00} GHz (base)");
            var load = p.I64("LoadPercentage");
            if (load is not null) r.Info($"Uso antes do teste: {load}%");
        }

        var t0 = Temperature();
        if (t0 is not null) r.Info($"Temperatura antes do teste (sensor ACPI): {t0:0} °C");

        // Teste de estresse: todos os núcleos repetem o mesmo cálculo e o resultado precisa bater sempre
        int threads = Environment.ProcessorCount;
        ulong reference = Work(42);
        long iterations = 0, mismatches = 0;
        var sw = Stopwatch.StartNew();

        r.Info($"Teste de estresse: {threads} threads por {StressSeconds} segundos...");
        var task = Task.Run(() => Parallel.For(0, threads,
            new ParallelOptions { MaxDegreeOfParallelism = threads }, _ =>
            {
                while (sw.Elapsed.TotalSeconds < StressSeconds && !ct.IsCancellationRequested)
                {
                    if (Work(42) != reference) Interlocked.Increment(ref mismatches);
                    Interlocked.Increment(ref iterations);
                }
            }));

        double? tPeak = t0;
        while (!task.Wait(500))
        {
            r.Progress = Math.Min(99, 100 * sw.Elapsed.TotalSeconds / StressSeconds);
            if (Temperature() is double t && (tPeak is null || t > tPeak)) tPeak = t;
        }
        ct.ThrowIfCancellationRequested();

        double perSec = iterations / sw.Elapsed.TotalSeconds;
        if (mismatches == 0)
            r.Ok($"Estresse concluído: {iterations:N0} cálculos ({perSec:N0}/s), todos com resultado correto");
        else
            r.Error($"{mismatches:N0} cálculos deram resultado ERRADO. Sinal de instabilidade (superaquecimento, overclock ou defeito).",
                todo: "O processador errou cálculos: desfaça overclock, limpe o cooler e troque a pasta térmica.");

        if (tPeak is double tp)
        {
            string t = $"Temperatura máxima durante o teste (sensor ACPI): {tp:0} °C";
            if (tp >= 95) r.Error(t + ". Muito quente! Limpe o cooler e troque a pasta térmica.",
                todo: "Limpe o cooler do processador e troque a pasta térmica: ele está muito quente.");
            else if (tp >= 85) r.Warn(t + ". Está quente; verifique a ventilação.",
                todo: "Verifique a ventilação do processador (poeira no cooler, ventoinhas paradas).");
            else r.Ok(t);
        }
        else
        {
            r.Info("Este PC não expõe a temperatura da CPU ao Windows (comum em desktops).");
        }

        r.Finish();
    }

    private static ulong Work(int seed)
    {
        ulong h = 1469598103934665603UL;
        double acc = seed;
        for (int i = 1; i < 20_000; i++)
        {
            acc = Math.Sqrt(acc * 1.000001 + i) + Math.Sin(i * 0.001) * Math.Log(i + 1.5);
            h ^= (ulong)BitConverter.DoubleToInt64Bits(acc);
            h *= 1099511628211UL;
            h = (h << 13) | (h >> 51);
        }
        return h;
    }

    private static double? Temperature()
    {
        var temps = Wmi.Query(Wmi.Root, "SELECT CurrentTemperature FROM MSAcpi_ThermalZoneTemperature")
            .Select(t => t.U64("CurrentTemperature") / 10.0 - 273.15)
            .Where(c => c > 5 && c < 125)
            .ToList();
        return temps.Count > 0 ? temps.Max() : null;
    }
}

public static class WheaTest
{
    public static void Run(TestResult r, CancellationToken ct)
    {
        var evs = Events.Query("System",
            "*[System[Provider[@Name='Microsoft-Windows-WHEA-Logger'] and " + Events.LastDays(30) + "]]", 500);

        var fatal = evs.Where(e => e.Level is 1 or 2).ToList();
        var corrected = evs.Where(e => e.Level is 3 or 4).ToList();

        if (evs.Count == 0)
        {
            r.Ok("Nenhum erro de hardware (CPU, memória, PCIe) registrado pelo Windows nos últimos 30 dias");
        }
        else
        {
            if (fatal.Count > 0)
            {
                r.Error($"{fatal.Count} erro(s) GRAVE(S) de hardware nos últimos 30 dias",
                    todo: "Leve o PC a um técnico: o Windows registrou erros graves de hardware.");
                foreach (var e in fatal.Take(5)) r.Info("  " + Events.Describe(e));
            }
            if (corrected.Count > 0)
            {
                string t = $"{corrected.Count} erro(s) de hardware corrigidos automaticamente nos últimos 30 dias";
                if (corrected.Count >= 10) r.Warn(t + ". Quantidade alta, pode indicar componente começando a falhar.",
                    todo: "Fique de olho no hardware: há muitos erros corrigidos, sinal de componente começando a falhar.");
                else r.Info(t);
                foreach (var e in corrected.Take(3)) r.Info("  " + Events.Describe(e));
            }
        }
        r.Finish();
    }
}

public static class BatteryTest
{
    public static void Run(TestResult r, CancellationToken ct)
    {
        var bats = Wmi.Query(Wmi.Cim, "SELECT Name, EstimatedChargeRemaining, BatteryStatus FROM Win32_Battery");
        if (bats.Count == 0)
        {
            r.Info("Nenhuma bateria encontrada (computador de mesa).");
            r.Finish("Sem bateria: nada para testar.");
            return;
        }

        foreach (var b in bats)
        {
            string status = b.U64("BatteryStatus") == 2 ? "na tomada" : "usando bateria";
            r.Info($"{b.Str("Name")}: carga atual {b.U64("EstimatedChargeRemaining")}% ({status})");
        }

        var design = Wmi.Query(Wmi.Root, "SELECT DesignedCapacity FROM BatteryStaticData").Select(x => x.U64("DesignedCapacity")).ToList();
        var full = Wmi.Query(Wmi.Root, "SELECT FullChargedCapacity FROM BatteryFullChargedCapacity").Select(x => x.U64("FullChargedCapacity")).ToList();
        var cycles = Wmi.Query(Wmi.Root, "SELECT CycleCount FROM BatteryCycleCount").Select(x => x.U64("CycleCount")).ToList();

        ulong d = (ulong)design.Sum(x => (long)x), f = (ulong)full.Sum(x => (long)x);
        if (d > 0 && f > 0)
        {
            double health = Math.Min(100, 100.0 * f / d);
            string t = $"Saúde da bateria: {health:0}% (carga máxima {f:N0} mWh de {d:N0} mWh originais)";
            if (health < 50) r.Error(t + ". A bateria está bem desgastada; considere trocar.", todo: "Troque a bateria: ela está muito desgastada.");
            else if (health < 80) r.Warn(t + ". Desgaste moderado.");
            else r.Ok(t);
        }
        else
        {
            r.Info("O fabricante não informa a capacidade original da bateria ao Windows.");
        }

        if (cycles.Count > 0 && cycles.Sum(x => (long)x) > 0) r.Info($"Ciclos de carga: {cycles.Sum(x => (long)x)}");
        r.Finish();
    }
}

public static class DriversTest
{
    public static void Run(TestResult r, CancellationToken ct)
    {
        var all = Wmi.Query(Wmi.Cim, "SELECT ConfigManagerErrorCode FROM Win32_PnPEntity");
        var bad = Wmi.Query(Wmi.Cim, "SELECT Name, ConfigManagerErrorCode, PNPClass FROM Win32_PnPEntity WHERE ConfigManagerErrorCode <> 0");
        r.Progress = 60;

        int problems = 0;
        foreach (var d in bad)
        {
            int code = (int)d.U64("ConfigManagerErrorCode");
            if (code == 45) continue; // dispositivo desconectado: normal
            string name = d.Str("Name") is { Length: > 0 } n ? n : "Dispositivo desconhecido";
            string text = $"{name}: {Describe(code)}";
            if (code is 22 or 29) r.Info(text);
            else { r.Error(text, todo: $"Reinstale ou atualize o driver de \"{name}\" (Gerenciador de Dispositivos ou site do fabricante)."); problems++; }
        }

        if (problems == 0) r.Ok($"Todos os {all.Count} dispositivos estão funcionando com drivers corretos");
        r.Finish(problems == 0 ? null : $"{problems} dispositivo(s) com problema de driver.");
    }

    private static string Describe(int code) => code switch
    {
        1 => "não está configurado corretamente",
        3 => "driver corrompido ou falta de memória",
        10 => "o dispositivo não pode ser iniciado",
        12 => "recursos insuficientes",
        14 => "é necessário reiniciar o computador",
        18 => "é necessário reinstalar os drivers",
        19 => "configuração no registro corrompida",
        21 => "o Windows está removendo o dispositivo",
        22 => "dispositivo desativado",
        24 => "dispositivo ausente ou não funcionando",
        28 => "DRIVER NÃO INSTALADO",
        29 => "desativado pelo firmware (BIOS)",
        31 => "não está funcionando corretamente",
        32 => "serviço do driver desativado",
        37 => "falha ao inicializar o driver",
        39 => "driver corrompido ou ausente",
        43 => "o Windows parou o dispositivo porque ele relatou problemas",
        48 => "driver bloqueado por incompatibilidade",
        52 => "assinatura digital do driver não verificada",
        _ => $"erro código {code}",
    };
}

