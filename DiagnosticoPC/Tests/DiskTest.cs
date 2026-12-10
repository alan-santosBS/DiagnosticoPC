using System.ComponentModel;
using System.Diagnostics;
using DiagnosticoPC.Core;
using Microsoft.Win32.SafeHandles;

namespace DiagnosticoPC.Tests;

public enum DiskScanMode { Rapida, Aprofundada, Completa }

/// <summary>Um disco físico do computador (aparece na lista de seleção).</summary>
public class DiskInfo : INotifyPropertyChanged
{
    private bool _isSelected = true;

    public int Number { get; init; }
    public string Model { get; init; } = "";
    public string Serial { get; init; } = "";
    public string MediaType { get; init; } = "";
    public string BusType { get; init; } = "";
    public ulong Size { get; init; }
    public int HealthCode { get; init; }
    public ushort[] OperationalStatus { get; init; } = Array.Empty<ushort>();
    public string Letters { get; init; } = "";

    public bool IsSsd => MediaType == "SSD";
    public string Label => $"Disco {Number}: {Model}";
    public string SubLabel => $"{Fmt.Bytes(Size)} · {MediaType} · {BusType}" + (Letters.Length > 0 ? $" · {Letters}" : "");

    public bool IsSelected
    {
        get => _isSelected;
        set { _isSelected = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected))); }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public static List<DiskInfo> ListAll()
    {
        var list = new List<DiskInfo>();
        foreach (var d in Wmi.Query(Wmi.Storage, "SELECT * FROM MSFT_PhysicalDisk"))
        {
            if (!int.TryParse(d.Str("DeviceId"), out int number)) continue;
            var letters = Wmi.Query(Wmi.Storage, $"SELECT DriveLetter FROM MSFT_Partition WHERE DiskNumber = {number}")
                .Select(p => DriveLetter(p))
                .Where(c => c != '\0')
                .Select(c => $"{c}:")
                .ToList();

            ushort[] op = Array.Empty<ushort>();
            try { if (d.Prop("OperationalStatus") is ushort[] arr) op = arr; } catch { }

            list.Add(new DiskInfo
            {
                Number = number,
                Model = d.Str("FriendlyName") is { Length: > 0 } n ? n : d.Str("Model"),
                Serial = d.Str("SerialNumber"),
                MediaType = MediaName((int)d.U64("MediaType")),
                BusType = BusName((int)d.U64("BusType")),
                Size = d.U64("Size"),
                HealthCode = (int)d.U64("HealthStatus"),
                OperationalStatus = op,
                Letters = string.Join(" ", letters),
            });
        }
        return list.OrderBy(d => d.Number).ToList();
    }

    public static char DriveLetter(System.Management.ManagementBaseObject p)
    {
        try { var v = p.Prop("DriveLetter"); return v == null ? '\0' : Convert.ToChar(v); } catch { return '\0'; }
    }

    private static string MediaName(int m) => m switch { 3 => "HDD", 4 => "SSD", 5 => "SCM", _ => "tipo não informado" };

    private static string BusName(int b) => b switch
    {
        1 => "SCSI", 2 => "SSA", 3 => "ATA", 4 => "1394", 5 => "SSA", 6 => "Fibre Channel", 7 => "USB", 8 => "RAID",
        9 => "iSCSI", 10 => "SAS", 11 => "SATA", 12 => "SD", 13 => "MMC", 15 => "Virtual", 16 => "Storage Spaces",
        17 => "NVMe", 18 => "SCM", 19 => "UFS",
        _ => "barramento desconhecido",
    };
}

public static class DiskTest
{
    public static void Run(TestResult r, DiskInfo d, DiskScanMode mode, bool isAdmin, CancellationToken ct)
    {
        r.Info($"{d.Model} — {Fmt.Bytes(d.Size)} — {d.MediaType} via {d.BusType}" +
               (d.Serial.Length > 0 ? $" — nº de série {d.Serial}" : ""));

        // 1) Saúde informada pelo próprio Windows / controlador
        switch (d.HealthCode)
        {
            case 0: r.Ok("Status de saúde do Windows: Íntegro"); break;
            case 1: r.Warn("Status de saúde do Windows: AVISO. O disco está reportando problemas. Faça backup.", todo: Backup(d)); break;
            case 2: r.Error("Status de saúde do Windows: NÃO ÍNTEGRO. Há risco de perda de dados. Faça backup imediatamente!", todo: Backup(d)); break;
            default: r.Info("Status de saúde do Windows: desconhecido"); break;
        }

        var badOp = d.OperationalStatus.Where(s => s != 2).ToList();
        foreach (var s in badOp)
        {
            var (bad, text) = OpStatus(s);
            if (bad) r.Error($"Estado operacional: {text}", todo: Backup(d));
            else r.Info($"Estado operacional: {text}");
        }

        // 2) SMART (previsão de falha)
        var dd = Wmi.First(Wmi.Cim, $"SELECT Status, PNPDeviceID FROM Win32_DiskDrive WHERE Index = {d.Number}");
        var smart = dd?.Str("Status") ?? "";
        if (smart.Equals("OK", StringComparison.OrdinalIgnoreCase)) r.Ok("SMART: nenhuma falha prevista");
        else if (smart.Contains("Pred", StringComparison.OrdinalIgnoreCase))
            r.Error("SMART PREVÊ FALHA neste disco. Faça backup dos seus arquivos imediatamente e planeje a troca.", todo: Backup(d));
        else if (smart.Length > 0) r.Warn($"SMART: status \"{smart}\"");
        SmartDetails.Run(r, d, dd?.Str("PNPDeviceID") ?? "", isAdmin);
        r.Progress = 8;

        // 3) Contadores de confiabilidade (temperatura, desgaste, erros, horas ligado)
        Reliability(r, d, isAdmin);
        r.Progress = 12;

        // 4) Partições / volumes
        Volumes(r, d);
        r.Progress = 15;

        // 5) Erros do disco registrados pelo Windows (últimos 30 dias)
        DiskEvents(r, d);
        r.Progress = 18;

        ct.ThrowIfCancellationRequested();

        // 6) Leitura da superfície
        SurfaceScan(r, d, mode, isAdmin, ct);

        r.Finish();
    }

    internal static string Nome(DiskInfo d) =>
        d.Letters.Length > 0 ? $"disco {d.Letters} ({d.Model})" : $"Disco {d.Number} ({d.Model})";

    internal static string Backup(DiskInfo d) =>
        $"Faça backup AGORA dos arquivos do {Nome(d)} e planeje a troca: ele mostra sinais de falha.";

    private static (bool bad, string text) OpStatus(ushort s) => s switch
    {
        3 => (true, "Degradado"),
        4 => (false, "Sob estresse"),
        5 => (true, "Falha prevista"),
        6 => (true, "Erro"),
        7 => (true, "Erro não recuperável"),
        12 => (true, "Sem contato"),
        13 => (true, "Comunicação perdida"),
        0xD002 => (true, "Comunicação perdida"),
        0xD003 => (true, "Falha prevista"),
        0xD005 => (true, "Erro de hardware"),
        0xD006 => (true, "Erro de transporte"),
        0xD007 => (false, "Iniciando"),
        0xD008 => (false, "Em manutenção"),
        0xD011 => (true, "Irresponsivo"),
        0xD012 => (true, "Removendo do pool"),
        _ => (false, $"código {s}"),
    };

    private static void Reliability(TestResult r, DiskInfo d, bool isAdmin)
    {
        var rc = Wmi.First(Wmi.Storage, $"SELECT * FROM MSFT_StorageReliabilityCounter WHERE DeviceId = '{d.Number}'");
        if (rc == null)
        {
            r.Info(isAdmin
                ? "Este disco não informa contadores de confiabilidade (temperatura, desgaste, erros)."
                : "Contadores de confiabilidade indisponíveis: execute o programa como administrador.");
            return;
        }

        var temp = rc.I64("Temperature");
        var tempMax = rc.I64("TemperatureMax");
        if (temp is > 0)
        {
            long limit = d.IsSsd ? 70 : 55;
            string t = $"Temperatura atual: {temp} °C" + (tempMax is > 0 ? $" (máxima registrada: {tempMax} °C)" : "");
            if (temp >= limit) r.Warn(t + $". Está alta para um {d.MediaType}; verifique a ventilação.",
                todo: $"Melhore a ventilação do {Nome(d)}: ele está esquentando demais.");
            else r.Ok(t);
        }

        var wear = rc.I64("Wear");
        if (wear is not null && (d.IsSsd || wear > 0))
        {
            string t = $"Desgaste do SSD: {wear}% da vida útil usada";
            if (wear >= 90) r.Error(t + ". O SSD está perto do fim da vida útil; planeje a troca.", todo: Backup(d));
            else if (wear >= 70) r.Warn(t);
            else r.Ok(t);
        }

        var rUnc = rc.I64("ReadErrorsUncorrected") ?? 0;
        var wUnc = rc.I64("WriteErrorsUncorrected") ?? 0;
        var rTot = rc.I64("ReadErrorsTotal") ?? 0;
        var wTot = rc.I64("WriteErrorsTotal") ?? 0;
        if (rUnc > 0 || wUnc > 0)
            r.Error($"Erros NÃO corrigidos: {rUnc} de leitura e {wUnc} de escrita. Pode haver perda de dados; faça backup.", todo: Backup(d));
        else if (rTot > 0 || wTot > 0)
            r.Info($"Erros corrigidos automaticamente pelo disco: {rTot} de leitura e {wTot} de escrita (todos recuperados).");
        else
            r.Ok("Nenhum erro de leitura/escrita registrado pelo disco");

        var hours = rc.I64("PowerOnHours");
        if (hours is > 0) r.Info($"Tempo total ligado: {hours:N0} horas (~{hours / 24.0 / 365:0.0} anos)");
    }

    private static void Volumes(TestResult r, DiskInfo d)
    {
        foreach (var p in Wmi.Query(Wmi.Storage, $"SELECT DriveLetter FROM MSFT_Partition WHERE DiskNumber = {d.Number}"))
        {
            char c = DiskInfo.DriveLetter(p);
            if (c == '\0') continue;
            try
            {
                var di = new DriveInfo($"{c}:\\");
                if (!di.IsReady) { r.Warn($"Unidade {c}: não está pronta"); continue; }
                double freePct = di.AvailableFreeSpace * 100.0 / di.TotalSize;
                string t = $"Unidade {c}: ({di.DriveFormat}) — {Fmt.Bytes(di.AvailableFreeSpace)} livres de {Fmt.Bytes(di.TotalSize)} ({freePct:0}%)";
                if (freePct < 5) r.Error(t + ". Quase sem espaço!", todo: $"Libere espaço na unidade {c}: (apague arquivos ou use a Limpeza de Disco).");
                else if (freePct < 10) r.Warn(t + ". Pouco espaço livre.", todo: $"Libere espaço na unidade {c}: (apague arquivos ou use a Limpeza de Disco).");
                else r.Ok(t);
            }
            catch (Exception ex) { r.Warn($"Unidade {c}: não foi possível ler ({ex.Message})"); }

            var vol = Wmi.First(Wmi.Cim, $"SELECT DirtyBitSet FROM Win32_Volume WHERE DriveLetter = '{c}:'");
            if (vol?.Prop("DirtyBitSet") is true)
                r.Warn($"O sistema de arquivos da unidade {c}: está marcado como \"sujo\": o Windows vai executar o CHKDSK na próxima inicialização.",
                    todo: $"Reinicie o PC e deixe o CHKDSK terminar a correção da unidade {c}: sem interromper.");
        }
    }

    private static void DiskEvents(TestResult r, DiskInfo d)
    {
        // disk 7 = bloco danificado, 11 = erro de controlador, 51 = erro de paginação, 153 = E/S repetida
        string xp = "*[System[Provider[@Name='disk'] and (EventID=7 or EventID=11 or EventID=51 or EventID=153) and " +
                    Events.LastDays(30) + "]]";
        string tag = $"Harddisk{d.Number}\\";
        var evs = Events.Query("System", xp, 1000)
            .Where(e =>
            {
                try { return e.Properties.Any(p => p.Value?.ToString()?.Contains(tag, StringComparison.OrdinalIgnoreCase) == true); }
                catch { return false; }
            })
            .ToList();

        if (evs.Count == 0)
        {
            r.Ok("Nenhum erro deste disco no log do Windows (últimos 30 dias)");
            return;
        }

        int badBlocks = evs.Count(e => e.Id == 7);
        string t = $"{evs.Count} erro(s) deste disco no log do Windows nos últimos 30 dias" +
                   (badBlocks > 0 ? $", incluindo {badBlocks} de BLOCO DANIFICADO" : "");
        if (badBlocks > 0 || evs.Count >= 10) r.Error(t, todo: Backup(d));
        else r.Warn(t, todo: $"Confira o cabo SATA e a conexão do {Nome(d)}: o Windows registrou erros de acesso a ele.");
        foreach (var e in evs.Take(5)) r.Info("  " + Events.Describe(e));
    }

    private const int Chunk = 1 << 20; // cada leitura = 1 MB

    private static void SurfaceScan(TestResult r, DiskInfo d, DiskScanMode mode, bool isAdmin, CancellationToken ct)
    {
        if (!isAdmin)
        {
            r.Warn("Leitura da superfície não realizada: é preciso executar o programa como administrador.",
                todo: "Execute o programa como administrador para fazer todos os testes de disco.");
            return;
        }
        if (d.Size < 64UL * 1024 * 1024)
        {
            r.Info("Disco muito pequeno para a leitura da superfície.");
            return;
        }

        SafeFileHandle h;
        try
        {
            h = File.OpenHandle($@"\\.\PhysicalDrive{d.Number}", FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        }
        catch (Exception ex)
        {
            r.Warn($"Não foi possível abrir o disco para leitura: {ex.Message}");
            return;
        }

        using (h)
        {
            var reader = new RawReader(h);
            if (mode == DiskScanMode.Completa) FullScan(r, d, reader, ct);
            else SampleScan(r, d, reader, mode == DiskScanMode.Rapida ? 400 : 4000, ct);
        }
    }

    private static double SlowMs(DiskInfo d) => d.IsSsd ? 250 : 1000;

    private static string Time(TimeSpan t) =>
        t.TotalHours >= 1 ? $"{(int)t.TotalHours}h{t.Minutes:00}min" : t.TotalMinutes >= 1 ? $"{t.Minutes}min{t.Seconds:00}s" : $"{t.Seconds}s";

    /// <summary>Lê "megabytes" trechos de 1 MB espalhados por todo o disco.</summary>
    private static void SampleScan(TestResult r, DiskInfo d, RawReader reader, int megabytes, CancellationToken ct)
    {
        var buf = new byte[Chunk];
        long span = ((long)d.Size - Chunk) & ~4095L;
        var rnd = new Random(1234);
        int bad = 0, slow = 0, done = 0;
        double totalMs = 0, maxMs = 0, slowMs = SlowMs(d);
        var sw = new Stopwatch();
        long totalBytes = (long)megabytes * Chunk;

        r.Info($"Leitura da superfície: {Fmt.Bytes(totalBytes)} em trechos de 1 MB espalhados por todo o disco " +
               $"({100.0 * totalBytes / d.Size:0.00}% do disco)...");

        for (int i = 0; i < megabytes; i++)
        {
            ct.ThrowIfCancellationRequested();
            long step = span / megabytes;
            long off = Math.Min(span, step * i + rnd.NextInt64(0, Math.Max(1, step))) & ~4095L;

            sw.Restart();
            try
            {
                if (reader.Read(buf, Chunk, off) <= 0) throw new IOException("nenhum byte lido");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                bad++;
                if (bad <= 10) r.Error($"Falha de leitura na posição {Fmt.Bytes(off)}: {ex.Message}");
            }
            sw.Stop();

            double ms = sw.Elapsed.TotalMilliseconds;
            totalMs += ms;
            maxMs = Math.Max(maxMs, ms);
            if (ms > slowMs) slow++;
            done++;
            r.Progress = 18 + 72.0 * done / megabytes;
            r.Summary = $"Lendo a superfície... {Fmt.Bytes((long)done * Chunk)} de {Fmt.Bytes(totalBytes)}";
        }

        string lido = Fmt.Bytes((long)done * Chunk);
        if (bad == 0) r.Ok($"Superfície: {lido} lidos sem nenhum erro");
        else r.Error($"Superfície: {bad} MB com ERRO de leitura (de {lido} lidos). O disco pode ter setores danificados; faça backup.", todo: Backup(d));

        double avg = totalMs / Math.Max(1, done);
        string lat = $"Tempo médio para ler 1 MB: {avg:0.0} ms (pior: {maxMs:0} ms)";
        if (slow > done * 0.05) r.Warn(lat + $". {slow} MB lidos com lentidão (> {slowMs:0} ms), possível sinal de desgaste.");
        else r.Ok(lat);

        // Velocidade sequencial (256 MB no meio do disco)
        try
        {
            long start = (span / 2) & ~4095L;
            int blocks = (int)Math.Min(256, ((long)d.Size - start) / Chunk);
            sw.Restart();
            for (int i = 0; i < blocks; i++)
            {
                ct.ThrowIfCancellationRequested();
                reader.Read(buf, Chunk, start + (long)i * Chunk);
                r.Progress = 90 + 10.0 * i / blocks;
            }
            sw.Stop();
            double mbps = blocks / sw.Elapsed.TotalSeconds;
            r.Info($"Velocidade de leitura sequencial: {mbps:0} MB/s");
            if (!d.IsSsd && mbps < 40) r.Warn("A velocidade está baixa para um HD. Pode indicar desgaste ou problema de conexão.");
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { r.Warn($"Não foi possível medir a velocidade sequencial: {ex.Message}"); }
    }

    /// <summary>Lê o disco inteiro, do início ao fim, em blocos de 1 MB.</summary>
    private static void FullScan(TestResult r, DiskInfo d, RawReader reader, CancellationToken ct)
    {
        long total = (long)d.Size;
        long blocks = (total + Chunk - 1) / Chunk;
        double slowMs = SlowMs(d);
        var buf = new byte[Chunk];
        long bad = 0, slow = 0, readBytes = 0;
        double maxMs = 0;
        var all = Stopwatch.StartNew();
        var sw = new Stopwatch();
        var nextUi = TimeSpan.Zero;

        r.Info($"Leitura completa: {Fmt.Bytes(total)}, do início ao fim do disco.");

        for (long b = 0; b < blocks; b++)
        {
            ct.ThrowIfCancellationRequested();
            long off = b * Chunk;
            int len = (int)Math.Min(Chunk, total - off) & ~511;
            if (len <= 0) break;

            sw.Restart();
            try
            {
                if (reader.Read(buf, len, off) <= 0) throw new IOException("nenhum byte lido");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                bad++;
                if (bad <= 20) r.Error($"Falha de leitura na posição {Fmt.Bytes(off)}: {ex.Message}");
            }
            sw.Stop();
            readBytes += len;

            double ms = sw.Elapsed.TotalMilliseconds;
            maxMs = Math.Max(maxMs, ms);
            if (ms > slowMs)
            {
                slow++;
                if (slow <= 10) r.Warn($"Trecho lento na posição {Fmt.Bytes(off)}: {ms:0} ms para ler 1 MB");
            }

            // Atualiza a tela uma vez por segundo
            if (all.Elapsed >= nextUi)
            {
                nextUi = all.Elapsed + TimeSpan.FromSeconds(1);
                double frac = (double)readBytes / total;
                double mbps = readBytes / (double)Chunk / Math.Max(0.001, all.Elapsed.TotalSeconds);
                var eta = TimeSpan.FromSeconds((total - readBytes) / (double)Chunk / Math.Max(0.001, mbps));
                r.Progress = 18 + 82 * frac;
                r.Summary = $"Lendo o disco inteiro... {Fmt.Bytes(readBytes)} de {Fmt.Bytes(total)} · {mbps:0} MB/s · " +
                            $"{Time(all.Elapsed)} decorridos · faltam ~{Time(eta)}";
            }
        }
        all.Stop();

        if (bad == 0) r.Ok($"Disco inteiro lido ({Fmt.Bytes(readBytes)}) sem nenhum erro");
        else r.Error($"{bad} MB com ERRO de leitura no disco inteiro. O disco tem setores danificados; faça backup e planeje a troca.", todo: Backup(d));

        if (slow > blocks * 0.01) r.Warn($"{slow} MB lidos com lentidão (> {slowMs:0} ms). Possível sinal de desgaste.");
        else if (slow > 0) r.Info($"{slow} MB lidos com lentidão (> {slowMs:0} ms), quantidade pequena.");
        else r.Ok("Nenhum trecho lento encontrado");

        double avg = readBytes / (double)Chunk / Math.Max(0.001, all.Elapsed.TotalSeconds);
        r.Info($"Tempo total: {Time(all.Elapsed)} · velocidade média: {avg:0} MB/s · pior leitura: {maxMs:0} ms");
        if (!d.IsSsd && avg < 40) r.Warn("A velocidade média está baixa para um HD. Pode indicar desgaste ou problema de conexão.");
    }

    /// <summary>Leitura direta de setores; usa RandomAccess e cai para FileStream se necessário.</summary>
    private sealed class RawReader
    {
        private readonly SafeFileHandle _h;
        private FileStream? _fs;

        public RawReader(SafeFileHandle h) => _h = h;

        public int Read(byte[] buf, int length, long offset)
        {
            if (_fs == null)
            {
                try { return RandomAccess.Read(_h, buf.AsSpan(0, length), offset); }
                catch (NotSupportedException) { _fs = new FileStream(_h, FileAccess.Read, 0); }
            }
            _fs.Position = offset;
            return _fs.Read(buf, 0, length);
        }
    }
}
