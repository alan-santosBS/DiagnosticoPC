using DiagnosticoPC.Core;

namespace DiagnosticoPC.Tests;

/// <summary>
/// Lê os atributos SMART detalhados do disco (setores realocados, pendentes, erros de cabo...).
/// Os dados vêm do driver de armazenamento do Windows (root\wmi) e exigem administrador.
/// </summary>
public static class SmartDetails
{
    private record Attr(byte Id, byte Current, byte Worst, ulong Raw, byte Threshold);

    private static readonly Dictionary<byte, string> Names = new()
    {
        [1] = "Taxa de erros de leitura",
        [3] = "Tempo para o motor girar",
        [5] = "Setores realocados",
        [7] = "Erros de posicionamento da cabeça",
        [9] = "Horas ligado",
        [10] = "Falhas ao girar o motor",
        [184] = "Erros de ponta a ponta",
        [187] = "Erros incorrigíveis reportados",
        [188] = "Comandos que expiraram",
        [194] = "Temperatura",
        [196] = "Eventos de realocação",
        [197] = "Setores pendentes",
        [198] = "Setores incorrigíveis",
        [199] = "Erros de comunicação (CRC)",
        [231] = "Vida útil restante do SSD",
        [233] = "Desgaste do SSD",
    };

    public static void Run(TestResult r, DiskInfo d, string pnpId, bool isAdmin)
    {
        if (!isAdmin)
        {
            r.Info("SMART detalhado (setores realocados, pendentes, erros de cabo): execute o programa como administrador para ver.");
            return;
        }

        var attrs = Read(pnpId);
        if (attrs == null)
        {
            r.Info(d.BusType.Contains("USB", StringComparison.OrdinalIgnoreCase)
                ? "SMART detalhado indisponível: discos USB normalmente não repassam esses dados ao Windows."
                : "SMART detalhado indisponível para este disco.");
            return;
        }

        string nome = DiskTest.Nome(d);
        ulong? Raw(byte id, int bytes = 4) =>
            attrs.TryGetValue(id, out var a) ? a.Raw & (bytes >= 6 ? 0xFFFFFFFFFFFFUL : (1UL << (8 * bytes)) - 1) : null;

        var realloc = Raw(5);
        var pending = Raw(197);
        var uncorr = Raw(198);
        var reported = Raw(187, 2);
        var crc = Raw(199);
        var spin = d.IsSsd ? null : Raw(10);

        // 1) Atributos que o próprio disco considera reprovados (valor normalizado abaixo do limite do fabricante)
        var failing = attrs.Values.Where(a => a.Threshold > 0 && a.Current > 0 && a.Current <= a.Threshold).ToList();
        var failedPast = attrs.Values.Where(a => a.Threshold > 0 && a.Worst > 0 && a.Worst <= a.Threshold && !failing.Contains(a)).ToList();
        foreach (var a in failing)
            r.Error($"SMART: o atributo \"{Name(a.Id)}\" está REPROVADO (valor {a.Current}, limite do fabricante {a.Threshold}). " +
                    "É isso que faz o disco avisar que vai falhar.", todo: DiskTest.Backup(d));
        foreach (var a in failedPast)
            r.Warn($"SMART: o atributo \"{Name(a.Id)}\" já ficou abaixo do limite no passado (pior valor {a.Worst}, limite {a.Threshold}).",
                   todo: DiskTest.Backup(d));

        // 2) Contadores de setores danificados
        if (realloc is ulong re)
        {
            string t = $"Setores realocados: {re:N0} (áreas danificadas que o disco já substituiu por reservas)";
            if (re >= 50) r.Error(t + ". Quantidade alta: a superfície está se deteriorando.", todo: DiskTest.Backup(d));
            else if (re > 0) r.Warn(t + ". Fique de olho: se esse número crescer, o disco está piorando.",
                                    todo: $"Acompanhe o {nome}: rode o diagnóstico de novo em algumas semanas e veja se os setores realocados aumentaram.");
            else r.Ok("Setores realocados: 0");
        }
        if (pending is ulong pe)
        {
            if (pe > 0) r.Error($"Setores pendentes: {pe:N0} (áreas que o disco NÃO consegue ler agora; os dados nelas podem estar perdidos).",
                                todo: DiskTest.Backup(d));
            else r.Ok("Setores pendentes: 0");
        }
        if (uncorr is ulong un)
        {
            if (un > 0) r.Error($"Setores incorrigíveis: {un:N0} (dados que o disco não conseguiu recuperar).", todo: DiskTest.Backup(d));
            else r.Ok("Setores incorrigíveis: 0");
        }
        if (reported is ulong rp && rp > 0)
        {
            string t = $"Erros incorrigíveis reportados: {rp:N0}";
            if (rp >= 10) r.Error(t, todo: DiskTest.Backup(d));
            else r.Warn(t, todo: DiskTest.Backup(d));
        }
        if (spin is ulong sp && sp > 0)
            r.Warn($"Falhas ao girar o motor: {sp:N0}. Pode ser problema mecânico ou energia insuficiente da fonte.", todo: DiskTest.Backup(d));

        // 3) Cabo
        if (crc is ulong cr)
        {
            if (cr is > 0 and < 10)
                r.Info($"Erros de comunicação (CRC): {cr:N0}. Valor baixo, sem importância (pode vir de um mau contato antigo). " +
                       "Só preocupa se aumentar nos próximos testes.");
            else if (cr >= 10)
                r.Warn($"Erros de comunicação (CRC): {cr:N0}. Esse contador quase sempre indica CABO SATA ruim ou mal encaixado, não o disco. " +
                       "Ele nunca zera; o que importa é se continua aumentando.",
                       todo: $"Troque o cabo SATA do {nome} (ou mude de porta na placa-mãe): há erros de comunicação.");
            else r.Ok("Erros de comunicação (CRC): 0. O cabo está bom");
        }

        // 4) Informações
        if (Raw(194, 1) is ulong temp && temp is > 0 and < 100) r.Info($"Temperatura (SMART): {temp} °C");
        if (Raw(9) is ulong hours && hours > 0) r.Info($"Horas ligado (SMART): {hours:N0} (~{hours / 24.0 / 365:0.0} anos)");

        // 5) Conclusão em linguagem simples
        bool superficie = (realloc ?? 0) > 0 || (pending ?? 0) > 0 || (uncorr ?? 0) > 0 || (reported ?? 0) > 0;
        bool cabo = (crc ?? 0) >= 10;
        if (superficie && cabo)
            r.Info("Conclusão do SMART: o DISCO tem setores danificados e, além disso, o cabo também apresentou erros.");
        else if (superficie)
            r.Info("Conclusão do SMART: o problema está no PRÓPRIO DISCO (setores danificados). Trocar o cabo não resolve.");
        else if (cabo)
            r.Info("Conclusão do SMART: a superfície do disco está boa; os erros vêm da comunicação (cabo SATA ou porta).");
        else if (failing.Count > 0)
            r.Info("Conclusão do SMART: o disco reprovou em um teste interno do fabricante, mesmo sem setores danificados contados.");
    }

    private static string Name(byte id) => Names.TryGetValue(id, out var n) ? n : $"atributo {id}";

    /// <summary>Lê a tabela de atributos e os limites do fabricante. Null se o disco não for encontrado.</summary>
    private static Dictionary<byte, Attr>? Read(string pnpId)
    {
        if (string.IsNullOrEmpty(pnpId)) return null;
        bool Match(System.Management.ManagementBaseObject o) =>
            o.Str("InstanceName").StartsWith(pnpId, StringComparison.OrdinalIgnoreCase);

        var data = Wmi.Query(Wmi.Root, "SELECT InstanceName, VendorSpecific FROM MSStorageDriver_FailurePredictData").FirstOrDefault(Match);
        if (data?.Prop("VendorSpecific") is not byte[] vs || vs.Length < 362) return null;

        var thr = Wmi.Query(Wmi.Root, "SELECT InstanceName, VendorSpecific FROM MSStorageDriver_FailurePredictThresholds")
            .FirstOrDefault(Match)?.Prop("VendorSpecific") as byte[];

        var thresholds = new Dictionary<byte, byte>();
        if (thr != null && thr.Length >= 362)
            for (int i = 0; i < 30; i++)
            {
                int o = 2 + i * 12;
                if (thr[o] != 0) thresholds[thr[o]] = thr[o + 1];
            }

        // Cada atributo: id(1) flags(2) atual(1) pior(1) bruto(6) reservado(1)
        var result = new Dictionary<byte, Attr>();
        for (int i = 0; i < 30; i++)
        {
            int o = 2 + i * 12;
            byte id = vs[o];
            if (id == 0) continue;
            ulong raw = 0;
            for (int b = 5; b >= 0; b--) raw = (raw << 8) | vs[o + 5 + b];
            result[id] = new Attr(id, vs[o + 3], vs[o + 4], raw, thresholds.GetValueOrDefault(id));
        }
        return result.Count > 0 ? result : null;
    }
}
