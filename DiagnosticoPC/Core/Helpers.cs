using System.Diagnostics.Eventing.Reader;
using System.Management;
using System.Security.Principal;

namespace DiagnosticoPC.Core;

public static class Fmt
{
    public static string Bytes(double b)
    {
        string[] u = { "B", "KB", "MB", "GB", "TB", "PB" };
        int i = 0;
        while (b >= 1024 && i < u.Length - 1) { b /= 1024; i++; }
        return $"{b:0.#} {u[i]}";
    }
}

public static class Env
{
    public static bool IsAdmin()
    {
        using var id = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
    }
}

/// <summary>Consultas WMI que nunca lançam exceção (retornam vazio em caso de falha).</summary>
public static class Wmi
{
    public const string Cim = @"root\cimv2";
    public const string Storage = @"root\Microsoft\Windows\Storage";
    public const string Root = @"root\wmi";

    public static List<ManagementBaseObject> Query(string ns, string query)
    {
        try
        {
            using var s = new ManagementObjectSearcher(ns, query);
            return s.Get().Cast<ManagementBaseObject>().ToList();
        }
        catch
        {
            return new List<ManagementBaseObject>();
        }
    }

    public static ManagementBaseObject? First(string ns, string query) => Query(ns, query).FirstOrDefault();

    public static object? Prop(this ManagementBaseObject o, string name)
    {
        try { return o[name]; } catch { return null; }
    }

    public static string Str(this ManagementBaseObject o, string name) => o.Prop(name)?.ToString()?.Trim() ?? "";

    public static ulong U64(this ManagementBaseObject o, string name)
    {
        try { var v = o.Prop(name); return v == null ? 0 : Convert.ToUInt64(v); } catch { return 0; }
    }

    public static long? I64(this ManagementBaseObject o, string name)
    {
        try { var v = o.Prop(name); return v == null ? null : Convert.ToInt64(v); } catch { return null; }
    }
}

/// <summary>Leitura do Visualizador de Eventos do Windows.</summary>
public static class Events
{
    public static string LastDays(int days) => $"TimeCreated[timediff(@SystemTime) <= {(long)days * 86_400_000}]";

    public static List<EventRecord> Query(string log, string xpath, int max = 500)
    {
        var list = new List<EventRecord>();
        try
        {
            var q = new EventLogQuery(log, PathType.LogName, xpath) { ReverseDirection = true };
            using var reader = new EventLogReader(q);
            EventRecord? e;
            while (list.Count < max && (e = reader.ReadEvent()) != null) list.Add(e);
        }
        catch { /* log inexistente ou sem permissão */ }
        return list;
    }

    public static string Describe(EventRecord e)
    {
        string d = "";
        try { d = e.FormatDescription() ?? ""; } catch { }
        d = d.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0) ?? $"Evento {e.Id}";
        if (d.Length > 180) d = d[..180] + "…";
        return $"{e.TimeCreated:dd/MM/yyyy HH:mm} — {d}";
    }
}
