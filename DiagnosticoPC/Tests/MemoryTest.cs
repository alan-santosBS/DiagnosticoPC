using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using DiagnosticoPC.Core;

namespace DiagnosticoPC.Tests;

public enum MemoryMode { Rapido, Normal, Intensivo }

public static unsafe class MemoryTest
{
    private const ulong MB = 1024UL * 1024;
    private const int PatternCount = 6;

    public static void Run(TestResult r, MemoryMode mode, CancellationToken ct)
    {
        // Informações dos pentes de memória
        ulong installed = 0;
        var modules = Wmi.Query(Wmi.Cim,
            "SELECT Capacity, Speed, ConfiguredClockSpeed, Manufacturer, PartNumber, DeviceLocator FROM Win32_PhysicalMemory");
        foreach (var m in modules)
        {
            ulong cap = m.U64("Capacity");
            installed += cap;
            ulong speed = m.U64("ConfiguredClockSpeed") is > 0 and var c ? c : m.U64("Speed");
            string desc = string.Join(" ", new[] { m.Str("Manufacturer"), m.Str("PartNumber") }.Where(s => s.Length > 0 && s.Trim('0').Length > 0 && !s.Equals("Unknown", StringComparison.OrdinalIgnoreCase)));
            r.Info($"{m.Str("DeviceLocator")}: {Fmt.Bytes(cap)}" +
                   (desc.Length > 0 ? $" — {desc}" : "") + (speed > 0 ? $" — {speed} MT/s" : ""));
        }
        if (modules.Count > 0) r.Info($"Total instalado: {Fmt.Bytes(installed)} em {modules.Count} pente(s)");

        var os = Wmi.First(Wmi.Cim, "SELECT FreePhysicalMemory, TotalVisibleMemorySize FROM Win32_OperatingSystem");
        ulong free = (os?.U64("FreePhysicalMemory") ?? 0) * 1024;
        if (free == 0) free = 1024 * MB;

        ulong size = mode switch
        {
            MemoryMode.Rapido => 512 * MB,
            MemoryMode.Normal => (ulong)(free * 0.40),
            _ => (ulong)(free * 0.70),
        };
        size = Math.Min(size, (ulong)(free * 0.75));
        size = Math.Max(size, 64 * MB);
        size = size / (16 * MB) * (16 * MB);

        r.Info($"Testando {Fmt.Bytes(size)} da memória livre ({Fmt.Bytes(free)} disponíveis) com {PatternCount} padrões de escrita/leitura...");
        r.Progress = 3;

        var (errors, tested, first) = PatternTest(size, ct, p => r.Progress = 3 + p * 90);

        if (errors == 0)
            r.Ok($"Nenhum erro: {Fmt.Bytes(tested)} gravados e conferidos {PatternCount} vezes sem divergência");
        else
            r.Error($"{errors:N0} ERRO(S) DE MEMÓRIA encontrados! Primeiro em {first}. A RAM provavelmente está com defeito; " +
                    "teste um pente de cada vez para descobrir qual.",
                    todo: "Troque a memória RAM com defeito: teste um pente de cada vez para descobrir qual está ruim.");

        // Resultado do teste completo do Windows (mdsched), se já foi executado
        var res = Events.Query("System", "*[System[Provider[@Name='Microsoft-Windows-MemoryDiagnostics-Results']]]", 1);
        if (res.Count > 0)
        {
            var e = res[0];
            bool clean = e.Id is 1101 or 1201;
            string when = $"{e.TimeCreated:dd/MM/yyyy}";
            if (clean) r.Ok($"Último teste completo do Windows (Diagnóstico de Memória, {when}): nenhum erro");
            else r.Error($"O último teste completo do Windows (Diagnóstico de Memória, {when}) ENCONTROU ERROS de hardware na memória.",
                todo: "Troque a memória RAM com defeito: teste um pente de cada vez para descobrir qual está ruim.");
        }
        else
        {
            r.Info("O teste completo de memória do Windows nunca foi executado neste PC.");
        }

        r.Info("Observação: com o Windows aberto só dá para testar a memória livre. Para verificar 100% da RAM, " +
               "use o botão \"Agendar teste completo de memória\" (roda ao reiniciar).");

        r.Finish();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Value(int pattern, ulong index) => pattern switch
    {
        0 => 0UL,
        1 => ~0UL,
        2 => 0x5555_5555_5555_5555UL,
        3 => 0xAAAA_AAAA_AAAA_AAAAUL,
        4 => index * 0x9E37_79B9_7F4A_7C15UL ^ (index >> 31),   // cada posição recebe um valor diferente
        _ => ~(index * 0xBF58_476D_1CE4_E5B9UL) ^ (index << 17),
    };

    private static (long errors, ulong tested, string first) PatternTest(ulong size, CancellationToken ct, Action<double> progress)
    {
        byte* mem = null;
        while (mem == null)
        {
            try { mem = (byte*)NativeMemory.Alloc((nuint)size); }
            catch (OutOfMemoryException)
            {
                size /= 2;
                if (size < 32 * MB) throw;
            }
        }

        nint basePtr = (nint)mem;
        const ulong Block = 16 * MB;
        int blocks = (int)(size / Block);
        ulong wordsPerBlock = Block / sizeof(ulong);
        long errors = 0;
        long firstErr = -1;
        int phases = PatternCount * 2;
        int phase = 0;
        int doneBlocks = 0;
        var opts = new ParallelOptions { CancellationToken = ct };

        try
        {
            for (int pat = 0; pat < PatternCount; pat++)
            {
                // Escreve o padrão em toda a área
                doneBlocks = 0;
                Parallel.For(0, blocks, opts, b =>
                {
                    ulong* p = (ulong*)(basePtr + (nint)((ulong)b * Block));
                    ulong idx0 = (ulong)b * wordsPerBlock;
                    for (ulong i = 0; i < wordsPerBlock; i++) p[i] = Value(pat, idx0 + i);
                    int d = Interlocked.Increment(ref doneBlocks);
                    if ((d & 3) == 0) progress((phase + (double)d / blocks) / phases);
                });
                phase++;

                // Lê de volta e confere
                doneBlocks = 0;
                Parallel.For(0, blocks, opts, b =>
                {
                    ulong* p = (ulong*)(basePtr + (nint)((ulong)b * Block));
                    ulong idx0 = (ulong)b * wordsPerBlock;
                    long local = 0;
                    for (ulong i = 0; i < wordsPerBlock; i++)
                    {
                        if (p[i] != Value(pat, idx0 + i))
                        {
                            local++;
                            Interlocked.CompareExchange(ref firstErr, (long)((idx0 + i) * sizeof(ulong)), -1);
                        }
                    }
                    if (local > 0) Interlocked.Add(ref errors, local);
                    int d = Interlocked.Increment(ref doneBlocks);
                    if ((d & 3) == 0) progress((phase + (double)d / blocks) / phases);
                });
                phase++;
            }
        }
        finally
        {
            NativeMemory.Free(mem);
        }

        string first = firstErr >= 0 ? $"deslocamento {Fmt.Bytes(firstErr)} do bloco testado" : "";
        return (errors, size, first);
    }
}
