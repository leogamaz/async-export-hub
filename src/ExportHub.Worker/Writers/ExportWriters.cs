using System.Globalization;
using System.Text;
using ClosedXML.Excel;
using ExportHub.Contracts;

namespace ExportHub.Worker.Writers;

public interface IExportWriter : IAsyncDisposable
{
    string Extension { get; }
    Task WriteBatchAsync(IReadOnlyList<OrderRow> rows, CancellationToken ct);
    Task CompleteAsync(CancellationToken ct);
}

public sealed class CsvExportWriter : IExportWriter
{
    private readonly StreamWriter _writer;
    private bool _headerWritten;

    public string Extension => ".csv";

    public CsvExportWriter(string filePath)
    {
        var utf8WithBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true);
        _writer = new StreamWriter(filePath, append: false, utf8WithBom);
    }

    public async Task WriteBatchAsync(IReadOnlyList<OrderRow> rows, CancellationToken ct)
    {
        if (!_headerWritten)
        {
            await _writer.WriteLineAsync("OrderNumber,CustomerName,CustomerEmail,Status,Region,TotalAmount,CreatedAt");
            _headerWritten = true;
        }

        foreach (var row in rows)
        {
            ct.ThrowIfCancellationRequested();
            var line = string.Join(',',
                Escape(row.OrderNumber),
                Escape(row.CustomerName),
                Escape(row.CustomerEmail),
                Escape(row.Status),
                Escape(row.Region),
                row.TotalAmount.ToString("0.00", CultureInfo.InvariantCulture),
                row.CreatedAt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
            await _writer.WriteLineAsync(line);
        }
    }

    public async Task CompleteAsync(CancellationToken ct)
    {
        if (!_headerWritten)
        {
            await _writer.WriteLineAsync("OrderNumber,CustomerName,CustomerEmail,Status,Region,TotalAmount,CreatedAt");
            _headerWritten = true;
        }

        await _writer.FlushAsync(ct);
    }

    public async ValueTask DisposeAsync()
    {
        await _writer.DisposeAsync();
    }

    public static string Escape(string? value)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        if (value.Contains(',') || value.Contains('"') || value.Contains('\n') || value.Contains('\r'))
        {
            return $"\"{value.Replace("\"", "\"\"")}\"";
        }
        return value;
    }
}

public sealed class XlsxExportWriter : IExportWriter
{
    private readonly string _filePath;
    private readonly XLWorkbook _workbook;
    private readonly IXLWorksheet _worksheet;
    private int _currentRow = 2;

    public string Extension => ".xlsx";

    public XlsxExportWriter(string filePath)
    {
        _filePath = filePath;
        _workbook = new XLWorkbook();
        _worksheet = _workbook.Worksheets.Add("Orders");

        string[] headers = ["OrderNumber", "CustomerName", "CustomerEmail", "Status", "Region", "TotalAmount", "CreatedAt"];
        for (var i = 0; i < headers.Length; i++)
        {
            var cell = _worksheet.Cell(1, i + 1);
            cell.Value = headers[i];
            cell.Style.Font.Bold = true;
        }
    }

    public Task WriteBatchAsync(IReadOnlyList<OrderRow> rows, CancellationToken ct)
    {
        foreach (var row in rows)
        {
            ct.ThrowIfCancellationRequested();
            _worksheet.Cell(_currentRow, 1).Value = row.OrderNumber;
            _worksheet.Cell(_currentRow, 2).Value = row.CustomerName;
            _worksheet.Cell(_currentRow, 3).Value = row.CustomerEmail;
            _worksheet.Cell(_currentRow, 4).Value = row.Status;
            _worksheet.Cell(_currentRow, 5).Value = row.Region;
            _worksheet.Cell(_currentRow, 6).Value = row.TotalAmount;
            _worksheet.Cell(_currentRow, 6).Style.NumberFormat.Format = "#,##0.00";
            _worksheet.Cell(_currentRow, 7).Value = row.CreatedAt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
            _currentRow++;
        }

        return Task.CompletedTask;
    }

    public async Task CompleteAsync(CancellationToken ct)
    {
        _worksheet.Columns().AdjustToContents(1, Math.Min(_currentRow, 100));
        await using var stream = File.Create(_filePath);
        _workbook.SaveAs(stream);
        await stream.FlushAsync(ct);
    }

    public ValueTask DisposeAsync()
    {
        _workbook.Dispose();
        return ValueTask.CompletedTask;
    }
}

public static class ExportWriterFactory
{
    public static IExportWriter Create(ExportFormat format, string tempFilePath) => format switch
    {
        ExportFormat.Csv => new CsvExportWriter(tempFilePath),
        ExportFormat.Xlsx => new XlsxExportWriter(tempFilePath),
        _ => throw new NotSupportedException($"Unsupported export format: {format}")
    };
}
