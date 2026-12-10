using System.Net;
using System.Text;
using DiagnosticoPC.Tests;

namespace DiagnosticoPC.Core;

/// <summary>O que o usuário escolheu na tela.</summary>
public class RunOptions
{
    public bool System { get; set; } = true;
    public bool Security { get; set; } = true;
    public bool Memory { get; set; } = true;
    public bool MemoryConfig { get; set; } = true;
    public bool Gpu { get; set; } = true;
    public bool Network { get; set; } = true;
    public MemoryMode MemoryMode { get; set; } = MemoryMode.Rapido;
    public List<DiskInfo> Disks { get; set; } = new();
    public DiskScanMode DiskMode { get; set; } = DiskScanMode.Rapida;
    public bool Cpu { get; set; } = true;
    public bool Whea { get; set; } = true;
    public bool Battery { get; set; } = true;
    public bool Drivers { get; set; } = true;
    public bool Integrity { get; set; }
    public IntegrityMode IntegrityMode { get; set; } = IntegrityMode.Rapido;
}

public record PlannedTest(TestResult Result, Action<CancellationToken> Run);

public static class Runner
{
    public static List<PlannedTest> Plan(RunOptions o)
    {
        bool admin = Env.IsAdmin();
        var list = new List<PlannedTest>();

        void Add(bool on, string title, string glyph, Action<TestResult, CancellationToken> run)
        {
            if (!on) return;
            var r = new TestResult(title, glyph);
            list.Add(new PlannedTest(r, ct => run(r, ct)));
        }

        Add(o.System, "Sistema e estabilidade", "\uE7F4", SystemTest.Run);
        Add(o.Security, "Segurança", "\uE72E", SecurityTest.Run);
        Add(o.Memory, "Memória RAM", "\uE964", (r, ct) => MemoryTest.Run(r, o.MemoryMode, ct));
        Add(o.MemoryConfig, "Configuração da memória", "\uE964", MemoryConfigTest.Run);
        foreach (var d in o.Disks)
            Add(true, $"Disco {d.Number}: {d.Model}", "\uEDA2", (r, ct) => DiskTest.Run(r, d, o.DiskMode, admin, ct));
        Add(o.Cpu, "Processador", "\uE950", CpuTest.Run);
        Add(o.Gpu, "Placa de vídeo", "\uE7F8", GpuTest.Run);
        Add(o.Network, "Rede e internet", "\uE968", NetworkTest.Run);
        Add(o.Whea, "Erros de hardware", "\uE9D9", WheaTest.Run);
        Add(o.Battery, "Bateria", "\uE83F", BatteryTest.Run);
        Add(o.Drivers, "Drivers e dispositivos", "\uE772", DriversTest.Run);
        Add(o.Integrity, "Integridade do Windows", "\uEA18", (r, ct) => IntegrityTest.Run(r, o.IntegrityMode, admin, ct));
        return list;
    }

    /// <summary>Executa os testes em sequência, sem travar a interface.</summary>
    public static async Task RunAllAsync(IList<PlannedTest> tests, Action<int>? onIndex, CancellationToken ct)
    {
        for (int i = 0; i < tests.Count; i++)
        {
            var t = tests[i];
            onIndex?.Invoke(i);
            if (ct.IsCancellationRequested) { t.Result.Finish("Cancelado pelo usuário.", TestStatus.Skipped); continue; }

            t.Result.Begin();
            try
            {
                await Task.Run(() => t.Run(ct), ct);
            }
            catch (OperationCanceledException)
            {
                t.Result.Finish("Cancelado pelo usuário.", TestStatus.Skipped);
            }
            catch (Exception ex)
            {
                t.Result.Error($"Falha inesperada ao executar o teste: {ex.Message}");
                t.Result.Finish("Não foi possível concluir este teste.");
            }
        }
    }

    public static TestStatus Overall(IEnumerable<TestResult> results)
    {
        var worst = TestStatus.Info;
        foreach (var r in results)
            if (StatusStyle.Rank(r.Status) > StatusStyle.Rank(worst)) worst = r.Status;
        return worst;
    }

    /// <summary>
    /// Resumo "O que fazer": junta as recomendações de todos os testes, primeiro as urgentes,
    /// mantendo a ordem dos testes e sem repetir.
    /// </summary>
    public static List<TodoItem> ActionPlan(IEnumerable<TestResult> results)
    {
        var list = new List<TodoItem>();
        foreach (var r in results)
        {
            if (r.Status is not (TestStatus.Error or TestStatus.Warning)) continue;
            var todos = r.Todos;
            if (todos.Count > 0) list.AddRange(todos);
            else list.Add(new TodoItem(r.Status, $"Confira os pontos marcados em \"{r.Title}\".", r.Title));
        }
        return list
            .OrderByDescending(t => StatusStyle.Rank(t.Priority)) // OrderBy é estável: mantém a ordem dos testes
            .GroupBy(t => t.Text).Select(g => g.First())
            .Select((t, i) => t with { Number = i + 1 })
            .ToList();
    }

    public static string BuildHtml(IList<TestResult> results)
    {
        static string E(string s) => WebUtility.HtmlEncode(s);
        var overall = Overall(results);
        var sb = new StringBuilder();
        sb.Append("""
<!DOCTYPE html><html lang="pt-BR"><head><meta charset="utf-8"><title>Relatório de diagnóstico do PC</title>
<style>
body{font-family:Segoe UI,Arial,sans-serif;background:#0d1117;color:#e6edf3;margin:0;padding:32px}
.wrap{max-width:960px;margin:auto}h1{margin:0 0 4px}.muted{color:#8b949e}
.card{background:#161b22;border:1px solid #30363d;border-left:6px solid var(--c);border-radius:8px;padding:16px 20px;margin:14px 0}
.head{display:flex;justify-content:space-between;align-items:center;gap:12px}.head h2{margin:0;font-size:18px}
.pill{background:var(--c);color:#fff;border-radius:12px;padding:3px 12px;font-size:13px;font-weight:600;white-space:nowrap}
ul{list-style:none;padding:0;margin:10px 0 0}li{padding:3px 0 3px 20px;position:relative}
li:before{content:"";position:absolute;left:4px;top:10px;width:8px;height:8px;border-radius:50%;background:var(--d)}
.banner{border-radius:8px;padding:16px 20px;margin:20px 0;background:#161b22;border:1px solid var(--c)}
.todo{background:#161b22;border:1px solid #30363d;border-radius:8px;padding:16px 20px}.todo h2{margin:0 0 8px;font-size:18px}
.todo ol{margin:0;padding-left:24px}.todo li{padding:6px 0;list-style:decimal}.todo li:before{display:none}
.todo li::marker{color:var(--c);font-weight:700}.tag{background:var(--c);color:#fff;border-radius:4px;padding:1px 7px;font-size:11px;font-weight:700;margin-right:8px}
.sec{font-size:15px;color:#8b949e;text-transform:uppercase;letter-spacing:.06em;margin:28px 0 0}
</style></head><body><div class="wrap">
""");
        sb.Append($"<h1>Relatório de diagnóstico do PC</h1><div class='muted'>{E(Environment.MachineName)} — gerado em {DateTime.Now:dd/MM/yyyy HH:mm}</div>");
        sb.Append($"<div class='banner' style='--c:{StatusStyle.Color(overall)}'><b>Resultado geral: {E(OverallTitle(overall))}</b></div>");

        var plan = ActionPlan(results);
        sb.Append("<div class='todo'><h2>O que fazer</h2>");
        if (plan.Count == 0) sb.Append("<p class='muted'>Nenhuma ação necessária. Está tudo em ordem.</p>");
        else
        {
            sb.Append("<ol>");
            foreach (var t in plan)
                sb.Append($"<li style='--c:{t.Color}'><span class='tag'>{t.Tag}</span>{E(t.Text)} <span class='muted'>· {E(t.Source)}</span></li>");
            sb.Append("</ol>");
        }
        sb.Append("</div><h2 class='sec'>Detalhes dos testes</h2>");
        foreach (var r in results)
        {
            sb.Append($"<div class='card' style='--c:{r.StatusColor}'><div class='head'><h2>{E(r.Title)}</h2><span class='pill'>{E(r.StatusText)}</span></div>");
            sb.Append($"<div class='muted'>{E(r.Summary)}</div><ul>");
            foreach (var d in r.Details) sb.Append($"<li style='--d:{d.Color}'>{E(d.Text)}</li>");
            sb.Append("</ul></div>");
        }
        sb.Append("</div></body></html>");
        return sb.ToString();
    }

    public static string OverallTitle(TestStatus s) => s switch
    {
        TestStatus.Error => "Foram encontrados problemas",
        TestStatus.Warning => "Funcionando, com pontos de atenção",
        TestStatus.Ok => "Está tudo certo!",
        _ => "Diagnóstico concluído",
    };
}
