using System.Diagnostics;
using System.Management;
using System.Net;
using System.Net.NetworkInformation;
using System.Text.RegularExpressions;
using DiagnosticoPC.Core;
using Microsoft.Win32;

namespace DiagnosticoPC.Tests;

// ─────────────────────────────── Segurança ───────────────────────────────
public static class SecurityTest
{
    public static void Run(TestResult r, CancellationToken ct)
    {
        Antivirus(r);
        r.Progress = 25;
        Firewall(r);
        r.Progress = 40;
        WindowsUpdate(r);
        r.Progress = 70;
        Tpm(r);
        SecureBoot(r);
        Uac(r);
        r.Finish();
    }

    private static void Antivirus(TestResult r)
    {
        var products = Wmi.Query(@"root\SecurityCenter2", "SELECT displayName, productState FROM AntiVirusProduct")
            .Select(p => (Name: p.Str("displayName"), State: (long)p.U64("productState")))
            .Where(p => p.Name.Length > 0)
            .GroupBy(p => p.Name).Select(g => g.First())
            .ToList();

        if (products.Count == 0)
        {
            r.Error("Nenhum antivírus encontrado! O computador está desprotegido.", todo: "Instale ou ative um antivírus (o Windows Defender é gratuito e já vem no Windows).");
            return;
        }

        bool anyActive = false;
        foreach (var (name, state) in products)
        {
            bool enabled = (state & 0x1000) != 0;
            bool upToDate = (state & 0x10) == 0;
            if (!enabled)
            {
                r.Info($"{name}: desativado" + (products.Count > 1 ? " (normal quando há outro antivírus ativo)" : ""));
                continue;
            }
            anyActive = true;
            if (upToDate) r.Ok($"Antivírus {name}: ativo e atualizado");
            else r.Warn($"Antivírus {name}: ativo, mas as definições de vírus estão DESATUALIZADAS",
                todo: $"Atualize o antivírus {name} (abra o programa e clique em atualizar).");
        }

        if (!anyActive) r.Error("Há antivírus instalado, mas nenhum está ativo. O computador está desprotegido.", todo: "Ative a proteção do antivírus.");

        // Detalhes extras do Windows Defender, quando ele é o antivírus ativo
        bool defenderActive = products.Any(p => p.Name.Contains("Defender", StringComparison.OrdinalIgnoreCase) && (p.State & 0x1000) != 0);
        var mp = defenderActive ? Wmi.First(@"root\Microsoft\Windows\Defender",
            "SELECT AntivirusEnabled, RealTimeProtectionEnabled, AntivirusSignatureLastUpdated FROM MSFT_MpComputerStatus") : null;
        if (mp != null && mp.Prop("AntivirusEnabled") is true)
        {
            if (mp.Prop("RealTimeProtectionEnabled") is false)
                r.Warn("Windows Defender: a proteção em tempo real está DESLIGADA",
                    todo: "Ligue a proteção em tempo real em Segurança do Windows > Proteção contra vírus e ameaças.");
            try
            {
                var upd = ManagementDateTimeConverter.ToDateTime(mp.Str("AntivirusSignatureLastUpdated"));
                int days = (int)(DateTime.Now - upd).TotalDays;
                string t = $"Windows Defender: definições atualizadas em {upd:dd/MM/yyyy}";
                if (days > 7) r.Warn(t + $" (há {days} dias)", todo: "Atualize as definições do Windows Defender.");
                else r.Ok(t);
            }
            catch { }
        }
    }

    private static void Firewall(TestResult r)
    {
        var profiles = Wmi.Query(@"root\StandardCimv2", "SELECT Name, Enabled FROM MSFT_NetFirewallProfile");
        if (profiles.Count == 0)
        {
            r.Info("Não foi possível verificar o firewall do Windows.");
            return;
        }

        var off = profiles.Where(p => p.U64("Enabled") == 0).Select(p => NomePerfil(p.Str("Name"))).ToList();
        if (off.Count == 0) r.Ok("Firewall do Windows: ligado em todas as redes");
        else
        {
            bool otherFw = Wmi.Query(@"root\SecurityCenter2", "SELECT productState FROM FirewallProduct")
                .Any(p => (p.U64("productState") & 0x1000) != 0);
            string t = $"Firewall do Windows DESLIGADO nas redes: {string.Join(", ", off)}";
            if (otherFw) r.Info(t + " (há outro firewall ativo cuidando da proteção)");
            else r.Error(t, todo: "Ligue o Firewall do Windows em Segurança do Windows > Firewall e proteção de rede.");
        }
    }

    private const string WuTodo = "Abra Configurações > Windows Update e instale as atualizações pendentes.";

    private static string NomePerfil(string n) => n switch
    {
        "Domain" => "Domínio",
        "Private" => "Privada",
        "Public" => "Pública",
        _ => n,
    };

    private static void WindowsUpdate(TestResult r)
    {
        DateTime? last = null;
        try
        {
            var type = Type.GetTypeFromProgID("Microsoft.Update.AutoUpdate");
            if (type != null)
            {
                dynamic au = Activator.CreateInstance(type)!;
                object v = au.Results.LastInstallationSuccessDate;
                if (v is DateTime dt && dt.Year > 2000) last = dt.ToLocalTime();
            }
        }
        catch { }

        if (last == null)
        {
            // Plano B: data da última atualização instalada
            last = Wmi.Query(Wmi.Cim, "SELECT InstalledOn FROM Win32_QuickFixEngineering")
                .Select(q => DateTime.TryParse(q.Str("InstalledOn"), out var d) ? d : (DateTime?)null)
                .Where(d => d != null).Max();
        }

        if (last == null)
        {
            r.Info("Não foi possível descobrir a data da última atualização do Windows.");
            return;
        }

        int days = (int)(DateTime.Now - last.Value).TotalDays;
        string t = $"Última atualização do Windows instalada em {last:dd/MM/yyyy} (há {days} dia(s))";
        if (days > 90) r.Error(t + ". O Windows está muito desatualizado; rode o Windows Update.", todo: WuTodo);
        else if (days > 45) r.Warn(t + ". Verifique o Windows Update.", todo: WuTodo);
        else r.Ok(t);
    }

    private static void Tpm(TestResult r)
    {
        var tpm = Wmi.First(@"root\cimv2\Security\MicrosoftTpm",
            "SELECT IsEnabled_InitialValue, IsActivated_InitialValue, SpecVersion FROM Win32_Tpm");
        if (tpm == null)
        {
            r.Info(Env.IsAdmin()
                ? "TPM: não encontrado ou desativado na BIOS (necessário para o Windows 11 e o BitLocker)."
                : "TPM: execute como administrador para verificar.");
            return;
        }
        string ver = tpm.Str("SpecVersion").Split(',').FirstOrDefault()?.Trim() ?? "";
        if (tpm.Prop("IsEnabled_InitialValue") is true && tpm.Prop("IsActivated_InitialValue") is true)
            r.Ok($"TPM {ver}: ativo");
        else
            r.Warn($"TPM {ver}: presente, mas desativado na BIOS", todo: "Ative o TPM na BIOS/UEFI (opção TPM, PTT ou fTPM).");
    }

    private static void SecureBoot(TestResult r)
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\SecureBoot\State");
            var v = key?.GetValue("UEFISecureBootEnabled");
            if (v == null) r.Info("Secure Boot: não suportado (o PC inicia em modo BIOS legado).");
            else if (Convert.ToInt32(v) == 1) r.Ok("Secure Boot: ativo");
            else r.Warn("Secure Boot: desativado. Ele protege contra vírus que atacam a inicialização; pode ser ativado na BIOS/UEFI.",
                todo: "Ative o Secure Boot na BIOS/UEFI (só funciona se o Windows foi instalado em modo UEFI).");
        }
        catch { }
    }

    private static void Uac(TestResult r)
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System");
            if (key?.GetValue("EnableLUA") is int lua && lua == 0)
                r.Warn("Controle de Conta de Usuário (UAC) DESLIGADO: programas podem fazer alterações sem pedir permissão.",
                    todo: "Religue o Controle de Conta de Usuário (pesquise \"UAC\" no menu Iniciar).");
            else r.Ok("Controle de Conta de Usuário (UAC): ligado");
        }
        catch { }
    }
}

// ─────────────────────────────── Placa de vídeo ───────────────────────────────
public static class GpuTest
{
    public static void Run(TestResult r, CancellationToken ct)
    {
        var vram = VramFromRegistry();
        var gpus = Wmi.Query(Wmi.Cim,
            "SELECT Name, PNPDeviceID, DriverVersion, DriverDate, AdapterRAM, CurrentHorizontalResolution, " +
            "CurrentVerticalResolution, CurrentRefreshRate, ConfigManagerErrorCode FROM Win32_VideoController")
            .Where(g => !g.Str("PNPDeviceID").StartsWith("ROOT\\", StringComparison.OrdinalIgnoreCase)) // ignora adaptadores virtuais
            .ToList();

        if (gpus.Count == 0)
        {
            r.Warn("Nenhuma placa de vídeo física encontrada.");
            r.Finish();
            return;
        }

        foreach (var g in gpus)
        {
            string name = g.Str("Name");
            ulong mem = vram.TryGetValue(name, out var m) ? m : g.U64("AdapterRAM");
            r.Info($"{name}" + (mem > 0 ? $" — {Fmt.Bytes(mem)} de memória de vídeo" : ""));

            ulong w = g.U64("CurrentHorizontalResolution"), h = g.U64("CurrentVerticalResolution");
            if (w > 0) r.Info($"Resolução atual: {w} x {h} a {g.U64("CurrentRefreshRate")} Hz");

            if (name.Contains("Microsoft Basic", StringComparison.OrdinalIgnoreCase))
            {
                r.Error("Está usando o driver GENÉRICO da Microsoft. Instale o driver do fabricante (NVIDIA, AMD ou Intel).",
                    todo: "Instale o driver da placa de vídeo pelo site do fabricante (NVIDIA, AMD ou Intel).");
                continue;
            }

            if (g.U64("ConfigManagerErrorCode") != 0)
                r.Error($"A placa de vídeo está com erro no Gerenciador de Dispositivos (código {g.U64("ConfigManagerErrorCode")}).",
                    todo: "Reinstale o driver da placa de vídeo pelo site do fabricante.");

            try
            {
                var date = ManagementDateTimeConverter.ToDateTime(g.Str("DriverDate"));
                int days = (int)(DateTime.Now - date).TotalDays;
                string t = $"Driver versão {g.Str("DriverVersion")}, de {date:dd/MM/yyyy}";
                if (days > 730) r.Warn(t + ". Driver com mais de 2 anos; atualize pelo site do fabricante.",
                    todo: $"Atualize o driver da {name} pelo site do fabricante.");
                else r.Ok(t);
            }
            catch { r.Info($"Driver versão {g.Str("DriverVersion")}"); }
        }
        r.Progress = 60;

        // Travamentos do driver de vídeo (TDR) nos últimos 30 dias
        var tdr = Events.Query("System",
            "*[System[Provider[@Name='Display'] and EventID=4101 and " + Events.LastDays(30) + "]]", 200);
        if (tdr.Count == 0) r.Ok("O driver de vídeo não travou nenhuma vez nos últimos 30 dias");
        else
        {
            string t = $"O driver de vídeo travou e se recuperou {tdr.Count} vez(es) nos últimos 30 dias";
            if (tdr.Count >= 10) r.Error(t + ". Pode ser driver com problema, superaquecimento da placa ou fonte fraca.",
                todo: "Atualize o driver de vídeo, limpe a placa de vídeo e verifique se a fonte aguenta o PC: o vídeo travou muitas vezes.");
            else if (tdr.Count >= 3) r.Warn(t + ". Atualize o driver e verifique a temperatura da placa.",
                todo: "Atualize o driver de vídeo e verifique a temperatura da placa.");
            else r.Info(t);
            r.Info($"  Último em {tdr[0].TimeCreated:dd/MM/yyyy HH:mm}");
        }

        r.Finish();
    }

    /// <summary>O WMI limita a memória de vídeo a 4 GB; o registro tem o valor real.</summary>
    private static Dictionary<string, ulong> VramFromRegistry()
    {
        var map = new Dictionary<string, ulong>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var cls = Registry.LocalMachine.OpenSubKey(
                @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}");
            if (cls == null) return map;
            foreach (var sub in cls.GetSubKeyNames().Where(n => n.All(char.IsDigit)))
            {
                try
                {
                    using var k = cls.OpenSubKey(sub);
                    if (k?.GetValue("DriverDesc") is string desc && k.GetValue("HardwareInformation.qwMemorySize") is long size && size > 0)
                        map[desc] = (ulong)size;
                }
                catch { }
            }
        }
        catch { }
        return map;
    }
}

// ─────────────────────────────── Rede e internet ───────────────────────────────
public static class NetworkTest
{
    public static void Run(TestResult r, CancellationToken ct)
    {
        var up = NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up &&
                        n.NetworkInterfaceType is not (NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel))
            .ToList();

        // Adaptadores de VPN e máquinas virtuais não são a conexão real do PC
        var virtuais = up.Where(IsVirtual).ToList();
        foreach (var name in virtuais
                     .Where(v => v.GetIPProperties().GatewayAddresses.Any(g => g.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork))
                     .Select(v => v.Description).Distinct())
            r.Info($"Adaptador virtual/VPN ignorado: {name}");

        var nics = up.Except(virtuais)
            .Where(n => n.GetIPProperties().GatewayAddresses.Any(g => g.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork))
            .ToList();

        if (nics.Count == 0)
        {
            r.Error("Nenhuma conexão de rede ativa (cabo desconectado ou Wi-Fi desligado).",
                todo: "Conecte o cabo de rede ou ligue o Wi-Fi.");
            r.Finish();
            return;
        }

        IPAddress? gateway = null;
        bool wifi = false;
        foreach (var n in nics)
        {
            bool isWifi = n.NetworkInterfaceType == NetworkInterfaceType.Wireless80211;
            wifi |= isWifi;
            string speed = n.Speed > 0 ? $"{n.Speed / 1_000_000:N0} Mbps" : "velocidade desconhecida";
            r.Info($"{(isWifi ? "Wi-Fi" : "Cabo")}: {n.Description} — {speed}");
            if (!isWifi && n.Speed > 0 && n.Speed < 1_000_000_000 && n.Speed >= 10_000_000)
                r.Info("  A placa conectou a menos de 1 Gbps. Se o seu roteador for gigabit, o cabo pode estar ruim.");
            gateway ??= n.GetIPProperties().GatewayAddresses
                .Select(g => g.Address)
                .FirstOrDefault(a => a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork);
        }

        if (wifi) WifiSignal(r);
        r.Progress = 10;

        // 1) Roteador
        if (gateway != null)
        {
            var (avg, loss) = PingMany(gateway, 20, ct, p => r.Progress = 10 + p * 30);
            if (loss >= 100) r.Error($"O roteador ({gateway}) não respondeu. Pode haver problema no cabo/Wi-Fi ou no roteador.",
                todo: "Reinicie o roteador e confira o cabo de rede ou o Wi-Fi.");
            else
            {
                string t = $"Roteador ({gateway}): {avg:0} ms de resposta, {loss:0}% de perda";
                double limit = wifi ? 30 : 5;
                if (loss >= 10) r.Error(t + ". Perda alta na rede local.", todo: NetTodo(wifi));
                else if (loss > 0 || avg > limit) r.Warn(t + (wifi ? ". Sinal do Wi-Fi pode estar fraco ou com interferência." : ". Verifique o cabo."), todo: NetTodo(wifi));
                else r.Ok(t);
            }
        }

        // 2) Internet
        var (iavg, iloss) = PingMany(IPAddress.Parse("1.1.1.1"), 20, ct, p => r.Progress = 40 + p * 35);
        if (iloss >= 100)
        {
            var (_, gloss) = PingMany(IPAddress.Parse("8.8.8.8"), 4, ct, _ => { });
            if (gloss >= 100) r.Error("Sem acesso à internet (os servidores de teste não responderam).",
                todo: "Reinicie o roteador; se a internet continuar fora, fale com o seu provedor.");
            else r.Warn("O servidor 1.1.1.1 não respondeu, mas o 8.8.8.8 sim. A internet funciona.");
        }
        else
        {
            string t = $"Internet: {iavg:0} ms de resposta, {iloss:0}% de perda";
            if (iloss >= 10) r.Error(t + ". Conexão instável; fale com seu provedor.", todo: "Fale com o seu provedor de internet: a conexão está perdendo pacotes.");
            else if (iloss > 0 || iavg > 100) r.Warn(t + ". Conexão lenta ou instável.", todo: "Reinicie o roteador; se a internet continuar lenta, fale com o seu provedor.");
            else r.Ok(t);
        }
        r.Progress = 80;

        // 3) DNS
        try
        {
            var sw = Stopwatch.StartNew();
            var task = Dns.GetHostAddressesAsync("www.microsoft.com", ct);
            if (!task.Wait(5000, ct)) throw new TimeoutException();
            sw.Stop();
            string t = $"DNS: nomes de sites resolvidos em {sw.ElapsedMilliseconds} ms";
            if (sw.ElapsedMilliseconds > 300) r.Warn(t + ". Está lento; trocar o DNS (ex.: 1.1.1.1 ou 8.8.8.8) pode deixar a navegação mais rápida.",
                todo: "Troque o DNS da conexão para 1.1.1.1 ou 8.8.8.8 para os sites abrirem mais rápido.");
            else r.Ok(t);
        }
        catch (OperationCanceledException) { throw; }
        catch
        {
            r.Error("DNS não está funcionando: o PC não consegue transformar endereços de sites em IPs. Os sites não vão abrir.",
                todo: "Reinicie o roteador ou troque o DNS da conexão para 1.1.1.1 ou 8.8.8.8.");
        }

        r.Finish();
    }

    private static readonly string[] VirtualWords =
    {
        "VPN", "Virtual", "TAP-", "Hyper-V", "VMware", "VirtualBox", "Radmin", "ZeroTier", "Tailscale",
        "WireGuard", "Hamachi", "Npcap", "Bluetooth", "WAN Miniport", "Loopback", "vEthernet",
    };

    private static bool IsVirtual(NetworkInterface n) =>
        VirtualWords.Any(w => n.Description.Contains(w, StringComparison.OrdinalIgnoreCase) ||
                              n.Name.Contains(w, StringComparison.OrdinalIgnoreCase));

    private static (double avg, double loss) PingMany(IPAddress ip, int count, CancellationToken ct, Action<double> progress)
    {
        using var ping = new Ping();
        var times = new List<long>();
        for (int i = 0; i < count; i++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var reply = ping.Send(ip, 1000);
                if (reply.Status == IPStatus.Success) times.Add(reply.RoundtripTime);
            }
            catch { }
            progress((i + 1.0) / count);
            Thread.Sleep(100);
        }
        double loss = 100.0 * (count - times.Count) / count;
        return (times.Count > 0 ? times.Average() : 0, loss);
    }

    private static string NetTodo(bool wifi) => wifi
        ? "Melhore a conexão Wi-Fi: aproxime o PC do roteador ou reinicie o roteador."
        : "Troque ou reconecte o cabo de rede e reinicie o roteador.";

    private static void WifiSignal(TestResult r)
    {
        try
        {
            var psi = new ProcessStartInfo("netsh", "wlan show interfaces")
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
            };
            using var p = Process.Start(psi)!;
            string output = p.StandardOutput.ReadToEnd();
            p.WaitForExit(5000);
            var m = Regex.Match(output, @"^\s*[^:\r\n]+:\s*(\d{1,3})\s*%\s*$", RegexOptions.Multiline);
            if (!m.Success) return;
            int signal = int.Parse(m.Groups[1].Value);
            string t = $"Sinal do Wi-Fi: {signal}%";
            if (signal < 40) r.Warn(t + ". Sinal fraco; aproxime-se do roteador ou use um repetidor.",
                todo: "Melhore o sinal do Wi-Fi: aproxime o PC do roteador ou use um repetidor.");
            else if (signal < 60) r.Info(t + " (razoável)");
            else r.Ok(t);
        }
        catch { }
    }
}

// ─────────────────────────────── Configuração da memória ───────────────────────────────
public static class MemoryConfigTest
{
    public static void Run(TestResult r, CancellationToken ct)
    {
        var mods = Wmi.Query(Wmi.Cim,
            "SELECT Capacity, Speed, ConfiguredClockSpeed, Manufacturer, PartNumber, DeviceLocator, BankLabel, SMBIOSMemoryType FROM Win32_PhysicalMemory")
            .Select(m => new
            {
                Cap = m.U64("Capacity"),
                Rated = m.U64("Speed"),
                Running = m.U64("ConfiguredClockSpeed"),
                Maker = Clean(m.Str("Manufacturer")),
                Part = m.Str("PartNumber"),
                Slot = m.Str("DeviceLocator"),
                Bank = m.Str("BankLabel"),
                Type = TypeName((int)m.U64("SMBIOSMemoryType")),
            }).ToList();

        if (mods.Count == 0)
        {
            r.Info("O Windows não informou os detalhes dos pentes de memória.");
            r.Finish();
            return;
        }

        // Slots
        var arr = Wmi.First(Wmi.Cim, "SELECT MemoryDevices, MaxCapacityEx, MaxCapacity FROM Win32_PhysicalMemoryArray");
        int slots = (int)(arr?.U64("MemoryDevices") ?? 0);
        ulong maxKb = 0;
        if (arr != null) maxKb = arr.U64("MaxCapacityEx") > 0 ? arr.U64("MaxCapacityEx") : arr.U64("MaxCapacity");
        ulong total = (ulong)mods.Sum(m => (double)m.Cap);
        string type = mods.Select(m => m.Type).FirstOrDefault(t => t.Length > 0) ?? "";

        r.Info($"{mods.Count} pente(s) {type} instalados, total {Fmt.Bytes(total)}" +
               (slots > 0 ? $" — {mods.Count} de {slots} slots ocupados" : ""));
        if (slots > mods.Count) r.Info($"Há {slots - mods.Count} slot(s) livre(s) para expansão");
        if (maxKb > 0)
        {
            var board = Wmi.First(Wmi.Cim, "SELECT Manufacturer, Product FROM Win32_BaseBoard");
            string model = board == null ? "" : $" ({board.Str("Manufacturer")} {board.Str("Product")})".Replace("( ", "(").Replace(" )", ")");
            r.Info($"Limite de memória informado pela BIOS: {Fmt.Bytes(maxKb * 1024.0)}. É um valor teórico: confira no manual " +
                   $"ou na caixa da placa-mãe{(model.Length > 3 ? model : "")} o limite garantido pelo fabricante, que pode ser menor.");
        }

        foreach (var m in mods)
        {
            string model = string.Join(" ", new[] { m.Maker, m.Part }.Where(s => s.Length > 0));
            r.Info($"  {m.Slot}{(m.Bank.Length > 0 ? $" ({m.Bank})" : "")}: {Fmt.Bytes(m.Cap)}" +
                   (model.Length > 0 ? $" — {model}" : "") + (m.Running > 0 ? $" — {m.Running} MT/s" : ""));
        }

        // Dual channel
        var channels = mods
            .Select(m => Regex.Match($"{m.Slot} {m.Bank}", @"(?:Channel|CHANNEL|Canal)\s*([A-H])", RegexOptions.IgnoreCase))
            .Where(mt => mt.Success).Select(mt => mt.Groups[1].Value.ToUpperInvariant()).Distinct().ToList();

        if (mods.Count == 1)
            r.Warn("Só há 1 pente: a memória funciona em single channel. Dois pentes iguais (dual channel) dariam até ~20% mais desempenho, principalmente com vídeo integrado.",
                todo: "Se quiser mais desempenho, use dois pentes iguais para ativar o dual channel.");
        else if (channels.Count >= 2)
            r.Ok($"Dual channel ativo: os pentes estão nos canais {string.Join(" e ", channels)}");
        else if (channels.Count == 1)
            r.Warn($"Todos os pentes estão no mesmo canal ({channels[0]}): a memória roda em single channel. " +
                   "Mude um dos pentes de slot (consulte o manual da placa-mãe, normalmente slots alternados).",
                   todo: "Mude um pente de memória de slot para ativar o dual channel (veja o manual da placa-mãe).");
        else
            r.Info("Não foi possível identificar os canais pelos nomes dos slots.");

        // Pentes diferentes
        if (mods.Count > 1)
        {
            if (mods.Select(m => m.Cap).Distinct().Count() > 1)
                r.Warn("Os pentes têm capacidades diferentes. O dual channel funciona só em parte da memória (modo flex).");

            var parts = mods.Select(m => m.Part.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (parts.Count > 1)
                r.Warn("Os pentes são de modelos/marcas diferentes. Geralmente funciona, mas pode causar instabilidade. " +
                       "Se o PC travar ou der tela azul, teste com um pente de cada vez.",
                       todo: "Se o PC travar ou der tela azul, teste com um pente de memória de cada vez: eles são de modelos diferentes.");
            else
                r.Ok("Todos os pentes são do mesmo modelo");

            var speeds = mods.Select(m => m.Running).Where(s => s > 0).Distinct().ToList();
            if (speeds.Count > 1)
                r.Warn($"Os pentes estão em velocidades diferentes ({string.Join(" / ", speeds)} MT/s).");
        }

        // Rodando abaixo da velocidade nominal
        var below = mods.Where(m => m.Rated > 0 && m.Running > 0 && m.Running < m.Rated).ToList();
        if (below.Count > 0)
        {
            var m = below[0];
            r.Info($"A memória está rodando a {m.Running} MT/s, abaixo da velocidade nominal de {m.Rated} MT/s. " +
                   (mods.Count > 1 && mods.Select(p => p.Rated).Distinct().Count() > 1
                       ? "Isso é normal: com pentes diferentes, todos rodam na velocidade do mais lento."
                       : "Ativar o perfil XMP/EXPO na BIOS pode liberar a velocidade total."));
        }

        r.Finish();
    }

    private static string Clean(string maker) =>
        maker.Trim('0', ' ').Length == 0 || maker.Equals("Unknown", StringComparison.OrdinalIgnoreCase) ? "" : maker;

    private static string TypeName(int t) => t switch
    {
        20 => "DDR", 21 => "DDR2", 24 => "DDR3", 26 => "DDR4", 30 => "LPDDR4", 34 => "DDR5", 35 => "LPDDR5",
        _ => "",
    };
}
