namespace SlauLab.Data;

// Owned by the UI thread. Workers operate on private snapshots.
public sealed class SystemSession
{
    private CancellationTokenSource? active;
    private readonly CalculationRunner runner;
    public IReadOnlyList<MethodRun> LastCalculation { get; private set; } = [];
    public string? CalculationWarning { get; private set; }
    public int DecimalPlaces { get; private set; } = 3;
    public SystemTable Table { get; private set; } = new();
    public long Version { get; private set; }
    public bool IsBusy => active != null;
    public event Action? ResultsReset;

    public SystemSession() : this(CalculationRunner.Default) { }

    internal SystemSession(CalculationRunner runner)
    {
        this.runner = runner;
        Table.Changed += OnEdited;
    }

    private void OnEdited()
    {
        CancelPending();
        LastCalculation = [];
        CalculationWarning = null;
        Version++;
        Table.ResetResults();
        ResultsReset?.Invoke();
    }

    private void Replace(SystemTable next)
    {
        CancelPending();
        Table.Changed -= OnEdited;
        Table = next;
        Table.Changed += OnEdited;
        LastCalculation = [];
        CalculationWarning = null;
        Version++;
    }

    public void Clear() => Replace(new SystemTable(Table.Size, null));

    public bool Resize(string text)
    {
        var next = Table.Resize(text);
        if (next == Table) return false;
        Replace(next);
        return true;
    }

    public void CancelPending()
    {
        var previous = active;
        active = null;
        previous?.Cancel();
    }

    public void SetDecimalPlaces(string text)
    {
        if (!NumericInput.TryInteger(NumericField.DecimalPlaces, text, out int digits) || digits == DecimalPlaces)
            return;
        DecimalPlaces = digits;
        if (LastCalculation.Count > 0) DisplayCalculation();
    }

    private void DisplayCalculation()
    {
        Table.Display(LastCalculation, DecimalPlaces);
        ResultsReset?.Invoke();
    }

    public async Task<(bool Applied, string? Error)> CalculateAsync(CancellationToken token = default)
    {
        if (IsBusy || token.IsCancellationRequested) return (false, null);
        using var request = CancellationTokenSource.CreateLinkedTokenSource(token);
        active = request;
        long version = Version;
        try
        {
            var input = new SystemTable(Table.Size, Table);
            var (runs, message) = await Task.Run(() => runner.Run(input, request.Token), request.Token);
            if (active != request || request.IsCancellationRequested || version != Version) return (false, null);
            if (runs == null) return (false, message);
            CalculationWarning = message;
            LastCalculation = runs;
            DisplayCalculation();
            return (true, null);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
            return (false, null);
        }
        finally
        {
            if (active == request) active = null;
        }
    }

    public async Task<string?> ExportExcelAsync(string path, CancellationToken token = default)
    {
        if (IsBusy) return "Дождитесь завершения текущей операции.";
        token.ThrowIfCancellationRequested();
        using var request = CancellationTokenSource.CreateLinkedTokenSource(token);
        active = request;
        try
        {
            var snapshot = new ExportSnapshot(this);
            return await Task.Run(() => ExcelSystemExporter.Save(path, snapshot, request.Token), request.Token);
        }
        finally
        {
            if (active == request) active = null;
        }
    }

    public Task<(bool Applied, string? Error)> GenerateAsync(
        Func<int, CancellationToken, Task<(SystemTable? Table, string? Error)>> generate) =>
        RunAsync(generate, allowResize: false);

    public Task<(bool Applied, string? Error)> ImportExcelAsync(string path) =>
        RunAsync((_, token) => Task.Run(() => ExcelSystemImporter.Import(path, token), token), allowResize: true);

    public Task<(bool Applied, string? Error)> ImportGoogleSheetsAsync(string link, GoogleSheetsApi? api = null) =>
        ImportGoogleSheetsAsync(link, GoogleSheetsImporter.Client, TimeSpan.FromSeconds(15), api);

    internal Task<(bool Applied, string? Error)> ImportGoogleSheetsAsync(string link, HttpClient client,
        TimeSpan timeout, GoogleSheetsApi? api = null) =>
        RunAsync((_, token) => GoogleSheetsImporter.ImportAsync(link, client, token, timeout, api), allowResize: true);

    public async Task<(Uri? Url, string? Error)> ExportGoogleSheetsAsync(GoogleSheetsApi api, CancellationToken token = default)
    {
        if (IsBusy) return (null, "Дождитесь завершения текущей операции.");
        using var request = CancellationTokenSource.CreateLinkedTokenSource(token);
        active = request;
        try
        {
            var snapshot = new ExportSnapshot(this);
            return await Task.Run(() => api.CreateAsync(snapshot, request.Token), request.Token);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
            return (null, "Экспорт отменён.");
        }
        finally
        {
            if (active == request) active = null;
        }
    }

    private async Task<(bool Applied, string? Error)> RunAsync(
        Func<int, CancellationToken, Task<(SystemTable? Table, string? Error)>> load, bool allowResize)
    {
        if (IsBusy) return (false, null);
        using var request = new CancellationTokenSource();
        active = request;
        long version = Version;
        try
        {
            var (candidate, error) = await load(Table.Size, request.Token);
            if (active != request || version != Version) return (false, null);
            if (candidate == null || error != null) return (false, error);
            if (!allowResize && candidate.Size != Table.Size) return (false, "Размер системы изменился.");
            active = null;
            Replace(candidate);
            return (true, null);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
            return (false, null);
        }
        finally
        {
            if (active == request) active = null;
        }
    }
}
