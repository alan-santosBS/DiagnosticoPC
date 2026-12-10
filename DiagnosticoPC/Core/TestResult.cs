using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;

namespace DiagnosticoPC.Core;

public enum TestStatus { Pending, Running, Info, Ok, Warning, Error, Skipped }

public static class StatusStyle
{
    public static string Color(TestStatus s) => s switch
    {
        TestStatus.Ok => "#2EA043",
        TestStatus.Warning => "#D29922",
        TestStatus.Error => "#F85149",
        TestStatus.Info => "#58A6FF",
        TestStatus.Running => "#A371F7",
        _ => "#6E7681",
    };

    public static string Text(TestStatus s) => s switch
    {
        TestStatus.Ok => "Tudo certo",
        TestStatus.Warning => "Atenção",
        TestStatus.Error => "Problema",
        TestStatus.Info => "Informativo",
        TestStatus.Running => "Executando",
        TestStatus.Skipped => "Cancelado",
        _ => "Aguardando",
    };

    // Ícones da fonte Segoe MDL2 Assets
    public static string Mark(TestStatus s) => s switch
    {
        TestStatus.Ok => "",
        TestStatus.Warning => "",
        TestStatus.Error => "",
        _ => "",
    };

    public static int Rank(TestStatus s) => s switch
    {
        TestStatus.Error => 3,
        TestStatus.Warning => 2,
        TestStatus.Ok => 1,
        _ => 0,
    };
}

public record DetailLine(TestStatus Status, string Text)
{
    public string Mark => StatusStyle.Mark(Status);
    public string Color => StatusStyle.Color(Status);
}

/// <summary>Uma recomendação do resumo "O que fazer".</summary>
public record TodoItem(TestStatus Priority, string Text, string Source)
{
    public string Color => StatusStyle.Color(Priority);
    public string Mark => StatusStyle.Mark(Priority);
    public string Tag => Priority == TestStatus.Error ? "URGENTE" : "RECOMENDADO";
    public int Number { get; init; }
}

/// <summary>Resultado de um teste, exibido como um "card" na interface.</summary>
public class TestResult : INotifyPropertyChanged
{
    private readonly object _lock = new();
    private TestStatus _status = TestStatus.Pending;
    private TestStatus _worst = TestStatus.Info;
    private string _summary = "Aguardando...";
    private double _progress;
    private bool _indeterminate;

    public TestResult(string title, string glyph)
    {
        Title = title;
        Glyph = glyph;
    }

    public string Title { get; }
    public string Glyph { get; }
    public ObservableCollection<DetailLine> Details { get; } = new();

    public TestStatus Status
    {
        get => _status;
        set
        {
            _status = value;
            OnChanged();
            OnChanged(nameof(StatusText));
            OnChanged(nameof(StatusColor));
            OnChanged(nameof(ProgressVisibility));
        }
    }

    public string Summary { get => _summary; set { _summary = value; OnChanged(); } }
    public double Progress
    {
        get => _progress;
        set
        {
            double v = Math.Clamp(value, 0, 100);
            if (Math.Abs(v - _progress) < 0.05) return;
            _progress = v;
            OnChanged();
            OnChanged(nameof(ProgressText));
        }
    }

    /// <summary>Indica que o teste encontrou algo que o programa pode oferecer para reparar.</summary>
    public bool RepairAvailable { get; set; }

    public bool Indeterminate
    {
        get => _indeterminate;
        set { if (_indeterminate == value) return; _indeterminate = value; OnChanged(); OnChanged(nameof(ProgressText)); }
    }

    public string ProgressText => Indeterminate ? "..." : $"{Progress:0}%";

    public string StatusText => StatusStyle.Text(Status);
    public string StatusColor => StatusStyle.Color(Status);
    public Visibility ProgressVisibility => Status == TestStatus.Running ? Visibility.Visible : Visibility.Collapsed;
    public TestStatus Worst => _worst;

    public void Begin()
    {
        Ui(() => Details.Clear());
        _worst = TestStatus.Info;
        lock (_lock) _todos.Clear();
        _progress = 0;
        OnChanged(nameof(Progress));
        OnChanged(nameof(ProgressText));
        Indeterminate = false;
        Summary = "Executando...";
        Status = TestStatus.Running;
    }

    public void Info(string text) => Add(TestStatus.Info, text);
    public void Ok(string text) => Add(TestStatus.Ok, text);
    /// <param name="todo">O que o usuário deve fazer (vai para o resumo "O que fazer").</param>
    public void Warn(string text, string? todo = null) { Add(TestStatus.Warning, text); if (todo != null) Todo(TestStatus.Warning, todo); }
    public void Error(string text, string? todo = null) { Add(TestStatus.Error, text); if (todo != null) Todo(TestStatus.Error, todo); }

    private readonly List<TodoItem> _todos = new();

    /// <summary>Recomendações geradas por este teste.</summary>
    public IReadOnlyList<TodoItem> Todos { get { lock (_lock) return _todos.ToList(); } }

    public void Todo(TestStatus priority, string text)
    {
        lock (_lock)
        {
            var i = _todos.FindIndex(t => t.Text == text);
            if (i < 0) _todos.Add(new TodoItem(priority, text, Title));
            else if (StatusStyle.Rank(priority) > StatusStyle.Rank(_todos[i].Priority)) _todos[i] = _todos[i] with { Priority = priority };
        }
    }

    private void Add(TestStatus s, string text)
    {
        lock (_lock)
        {
            if (StatusStyle.Rank(s) > StatusStyle.Rank(_worst)) _worst = s;
        }
        Ui(() => Details.Add(new DetailLine(s, text)));
    }

    /// <summary>Finaliza o teste: o status final é o pior item encontrado.</summary>
    public void Finish(string? summary = null)
    {
        Indeterminate = false;
        Progress = 100;
        Summary = summary ?? DefaultSummary(_worst);
        Status = _worst;
    }

    public void Finish(string summary, TestStatus forced)
    {
        Indeterminate = false;
        Summary = summary;
        Status = forced;
    }

    private static string DefaultSummary(TestStatus s) => s switch
    {
        TestStatus.Error => "Foram encontrados problemas. Veja os detalhes abaixo.",
        TestStatus.Warning => "Funcionando, mas há pontos de atenção.",
        TestStatus.Ok => "Nenhum problema encontrado.",
        _ => "Teste concluído.",
    };

    public static void Ui(Action a)
    {
        var d = Application.Current?.Dispatcher;
        if (d == null || d.CheckAccess()) a();
        else d.Invoke(a);
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
