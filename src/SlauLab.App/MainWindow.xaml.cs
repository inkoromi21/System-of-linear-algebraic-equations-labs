using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;
using SlauLab.Data;

namespace SlauLab.App;

public partial class MainWindow : Window
{
    private readonly SystemSession session = new();

    public MainWindow()
    {
        InitializeComponent();
        DecimalPlaces.Text = session.DecimalPlaces.ToString(CultureInfo.InvariantCulture);
        resultMinimums = ResultsTable.Columns.Select(c => c.MinWidth).ToArray();
        session.ResultsReset += ShowResults;
        Closed += (_, _) => session.CancelPending();
        InputTable.BeginningEdit += (_, _) => session.CancelPending();
        InputTable.SizeChanged += (_, _) => UpdateColumnWidths();
        MatrixSize.TextChanged += (_, _) => session.CancelPending();
        ShowTable();

        foreach (var box in new[] { MatrixSize, DecimalPlaces, RandomFrom, RandomTo })
        {
            box.KeyDown += FieldKeyDown;
            box.LostKeyboardFocus += FieldLostFocus;
            box.AllowDrop = false;
        }

        PreviewTextInput += CheckTyping;
        InputTable.AddHandler(TextBox.TextChangedEvent, new TextChangedEventHandler(ClearCellError));
        DataObject.AddPastingHandler(this, CheckPaste);
        InputTable.CommandBindings.Add(new CommandBinding(ApplicationCommands.Paste,
            PasteIntoCell, CanPasteIntoCell));
        InputTable.PreparingCellForEdit += (_, e) => e.EditingElement.AllowDrop = false;
        InputTable.CellEditEnding += CheckCell;
    }

    private void EditInputCell(object sender, MouseButtonEventArgs e)
    {
        if (Keyboard.Modifiers != ModifierKeys.None) return;
        var target = e.OriginalSource as DependencyObject;
        while (target is Visual && target is not DataGridCell && target != InputTable)
            target = VisualTreeHelper.GetParent(target);
        if (target is not DataGridCell { IsReadOnly: false, IsEditing: false } cell) return;

        e.Handled = true;
        // Keep the previous editor active if CheckCell rejects an unfinished number.
        if (!InputTable.CommitEdit(DataGridEditingUnit.Cell, true)) return;
        InputTable.CurrentCell = new DataGridCellInfo(cell.DataContext, cell.Column);
        InputTable.SelectedCells.Clear();
        cell.IsSelected = true;
        cell.Focus();
        if (InputTable.BeginEdit() && cell.Content is TextBox editor)
            editor.Focus();
    }

    private NumericField Field(TextBox box) =>
        box == MatrixSize ? NumericField.Size :
        box == DecimalPlaces ? NumericField.DecimalPlaces : NumericField.Decimal;

    private void CheckTyping(object sender, TextCompositionEventArgs e)
    {
        if (Keyboard.FocusedElement is TextBox box)
            e.Handled = !NumericInput.AcceptInsertion(Field(box), box.Text, box.SelectionStart,
                box.SelectionLength, e.Text, paste: false);
        else if (InputTable.IsKeyboardFocusWithin && InputTable.CurrentColumn is { IsReadOnly: false })
            e.Handled = !NumericInput.AcceptInsertion(NumericField.Decimal, "", 0, 0, e.Text, paste: false);
    }

    private void CheckPaste(object sender, DataObjectPastingEventArgs e)
    {
        if (e.OriginalSource is not TextBox box
            || e.DataObject.GetData(DataFormats.UnicodeText) is not string text
            || !NumericInput.AcceptInsertion(Field(box), box.Text, box.SelectionStart,
                box.SelectionLength, text, paste: true))
            e.CancelCommand();
        else
            e.FormatToApply = DataFormats.UnicodeText;
    }

    private void CanPasteIntoCell(object sender, CanExecuteRoutedEventArgs e)
    {
        e.CanExecute = InputTable.CurrentColumn is { IsReadOnly: false }
            && InputTable.SelectedCells.Count == 1 && Keyboard.FocusedElement is not TextBox;
    }

    private void PasteIntoCell(object sender, ExecutedRoutedEventArgs e)
    {
        if (InputTable.BeginEdit() && Keyboard.FocusedElement is TextBox editor)
        {
            editor.SelectAll();
            editor.Paste();
        }
    }

    private static void ClearCellError(object sender, TextChangedEventArgs e)
    {
        if (e.OriginalSource is TextBox editor && editor.Foreground == Brushes.Firebrick)
        {
            editor.ClearValue(ForegroundProperty);
            editor.ClearValue(ToolTipProperty);
        }
    }

    private static void CheckCell(object? sender, DataGridCellEditEndingEventArgs e)
    {
        if (e.EditAction != DataGridEditAction.Commit || e.EditingElement is not TextBox editor)
            return;

        // An empty cell can be cleared, but TryNumber never accepts it as input data.
        if (editor.Text.Length > 0 && !NumericInput.TryNumber(editor.Text, out _))
        {
            e.Cancel = true;
            editor.Foreground = Brushes.Firebrick;
            editor.ToolTip = "Завершите число или очистите ячейку.";
        }
    }

    private void FieldKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        var box = (TextBox)sender;
        ApplyField(box);
        box.SelectAll();
    }

    private void FieldLostFocus(object sender, KeyboardFocusChangedEventArgs e) =>
        ApplyField((TextBox)sender);

    private void ApplyField(TextBox box)
    {
        if (box == MatrixSize)
            ApplySize();
        else if (box == DecimalPlaces)
        {
            session.SetDecimalPlaces(box.Text);
            box.Text = session.DecimalPlaces.ToString(CultureInfo.InvariantCulture);
        }
        else
            ValidateRange();
    }

    private void ValidateRange()
    {
        bool valid = NumericInput.IsValidRange(RandomFrom.Text, RandomTo.Text);
        foreach (var box in new[] { RandomFrom, RandomTo })
        {
            if (valid)
            {
                box.ClearValue(BorderBrushProperty);
                box.ClearValue(ToolTipProperty);
            }
            else
            {
                box.BorderBrush = Brushes.Firebrick;
                box.ToolTip = "Введите два числа. Значение «От» не должно превышать «До».";
            }
        }
    }

    private async void ImportExcelClick(object sender, RoutedEventArgs e)
    {
        if (session.IsBusy) return;
        var dialog = new OpenFileDialog
        {
            Title = "Импорт из Excel",
            Filter = "Excel (*.xlsx)|*.xlsx",
            CheckFileExists = true
        };
        if (dialog.ShowDialog(this) == true)
            await LoadTableAsync(dialog.Title, () => session.ImportExcelAsync(dialog.FileName));
    }

    private void ImportGoogleSheetsClick(object sender, RoutedEventArgs e)
    {
        if (session.IsBusy || !CommitInput("Импорт из Google Таблиц")) return;
        var dialog = new GoogleSheetsImportWindow(session) { Owner = this };
        if (dialog.ShowDialog() == true) ShowTable();
    }

    private void ExportGoogleSheetsClick(object sender, RoutedEventArgs e)
    {
        if (session.IsBusy || !CommitInput("Экспорт в Google Таблицы")) return;
        new GoogleSheetsExportWindow(session) { Owner = this }.ShowDialog();
    }

    private async void ExportExcelClick(object sender, RoutedEventArgs e)
    {
        const string title = "Экспорт в Excel";
        if (session.IsBusy || !CommitInput(title)) return;
        var dialog = new SaveFileDialog
        {
            Title = title,
            Filter = "Excel (*.xlsx)|*.xlsx",
            DefaultExt = ".xlsx",
            FileName = "СЛАУ.xlsx",
            OverwritePrompt = true
        };
        if (dialog.ShowDialog(this) != true) return;

        SetOperationsEnabled(false);
        try
        {
            var error = await session.ExportExcelAsync(dialog.FileName);
            if (IsLoaded && error != null)
                MessageBox.Show(this, error, title, MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        catch (OperationCanceledException)
        {
            // Editing, clearing or closing the window cancels the pending save.
        }
        finally
        {
            SetOperationsEnabled(!session.IsBusy);
        }
    }

    private async void CalculateClick(object sender, RoutedEventArgs e)
    {
        const string title = "Расчёт";
        if (session.IsBusy || !CommitInput(title)) return;
        SetOperationsEnabled(false);
        try
        {
            var (applied, error) = await session.CalculateAsync();
            if (applied) error = session.CalculationWarning;
            if (IsLoaded && error != null)
                MessageBox.Show(this, error, title, MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            if (IsLoaded) SetOperationsEnabled(!session.IsBusy);
        }
    }

    private async void GenerateClick(object sender, RoutedEventArgs e)
    {
        string from = RandomFrom.Text, to = RandomTo.Text;
        bool fractional = Fractional.IsChecked == true;
        await LoadTableAsync("Генерация", () => session.GenerateAsync((size, token) =>
            Task.Run(() => SystemGenerator.Generate(size, from, to, fractional, Random.Shared, token), token)));
    }

    private bool CommitInput(string title)
    {
        if (InputTable.CommitEdit(DataGridEditingUnit.Cell, true)
            && InputTable.CommitEdit(DataGridEditingUnit.Row, true)) return true;
        MessageBox.Show(this, "Завершите ввод числа в ячейке.", title);
        return false;
    }

    private async Task LoadTableAsync(string title, Func<Task<(bool Applied, string? Error)>> load)
    {
        if (session.IsBusy || !CommitInput(title)) return;
        SetOperationsEnabled(false);
        try
        {
            var (applied, error) = await load();
            if (!IsLoaded) return;
            if (applied) ShowTable();
            else if (error != null)
                MessageBox.Show(this, error, title, MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            SetOperationsEnabled(!session.IsBusy);
        }
    }

    private void SetOperationsEnabled(bool enabled)
    {
        ExportGoogleSheets.IsEnabled = ImportGoogleSheets.IsEnabled = ExportExcel.IsEnabled = ImportExcel.IsEnabled = enabled;
        CalculateButton.IsEnabled = GenerateButton.IsEnabled = RandomFrom.IsEnabled = RandomTo.IsEnabled = Fractional.IsEnabled = enabled;
    }

    private void ClearClick(object sender, RoutedEventArgs e)
    {
        InputTable.CancelEdit(DataGridEditingUnit.Cell);
        InputTable.CancelEdit(DataGridEditingUnit.Row);
        session.Clear();
        SetOperationsEnabled(true);
        foreach (var box in new[] { RandomFrom, RandomTo })
        {
            box.ClearValue(BorderBrushProperty);
            box.ClearValue(ToolTipProperty);
        }
        ShowTable();
    }

    private void ApplySize()
    {
        if (InputTable.CommitEdit(DataGridEditingUnit.Cell, true)
            && InputTable.CommitEdit(DataGridEditingUnit.Row, true)
            && session.Resize(MatrixSize.Text))
            ShowTable();
        else
            MatrixSize.Text = session.Table.Size.ToString(CultureInfo.InvariantCulture);
    }

    private void WorkspaceSizeChanged(object sender, SizeChangedEventArgs e)
    {
        // Reserve one complete editable row plus the horizontal scrollbar.
        double gap = e.NewSize.Height < 265 ? 2 : 10;
        InputHeading.Margin = ResultHeading.Margin = GenerationHeading.Margin = new Thickness(0, 0, 0, gap);
        GenerationArea.Margin = GenerateButton.Margin = new Thickness(0, gap, 0, 0);
    }

    private void UpdateColumnWidths()
    {
        // Star columns force WPF to realize off-screen cells. Use their existing
        // minimum width when the columns cannot fit even without a scrollbar.
        var width = 42 + (session.Table.Size + 1) * 70 > InputTable.ActualWidth
            ? new DataGridLength(70)
            : new DataGridLength(1, DataGridLengthUnitType.Star);
        foreach (var column in InputTable.Columns.Skip(1))
            if (column.Width.UnitType != width.UnitType) column.Width = width;
    }

    private readonly double[] resultMinimums;

    private void ShowResults()
    {
        var rows = session.Table.Results;
        ResultsTable.ItemsSource = rows;
        // Keep the original star widths unless a number or status needs horizontal scrolling.
        for (int i = 1; i < ResultsTable.Columns.Count; i++)
        {
            var column = (DataGridTextColumn)ResultsTable.Columns[i];
            double width = resultMinimums[i];
            if (session.LastCalculation.Count > 0)
            {
                var cell = new TextBlock
                {
                    Style = column.ElementStyle, FontSize = ResultsTable.FontSize,
                    FontFamily = ResultsTable.FontFamily
                };
                foreach (var row in rows)
                {
                    cell.Text = i switch { 1 => row.Gaussian, 2 => row.Jordan, _ => row.Cramer };
                    cell.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                    width = Math.Max(width, Math.Ceiling(cell.DesiredSize.Width) + 4);
                }
            }
            column.MinWidth = width;
        }
    }

    private void ShowTable()
    {
        var table = session.Table;
        MatrixSize.Text = table.Size.ToString(CultureInfo.InvariantCulture);
        InputTable.ItemsSource = null;
        // The fixed columns are the row number and the right-hand side.
        var columns = InputTable.Columns;
        while (columns.Count > table.Size + 2)
            columns.RemoveAt(columns.Count - 2);

        for (int i = columns.Count - 2; i < table.Size; i++)
        {
            columns.Insert(i + 1, new DataGridTextColumn
            {
                Header = "A" + SystemTable.Subscript(i + 1),
                Width = new DataGridLength(1, DataGridLengthUnitType.Star),
                MinWidth = 70,
                ElementStyle = (Style)FindResource("TableCellText"),
                EditingElementStyle = (Style)FindResource("TableCellEditor"),
                Binding = new Binding($"A[{i}]") { Mode = BindingMode.TwoWay }
            });
        }

        UpdateColumnWidths();
        InputTable.ItemsSource = table.Rows;
        ShowResults();
    }
}
