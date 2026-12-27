using ClosedXML.Excel;
using ExportHub.Contracts;
using ExportHub.Worker.Writers;

namespace ExportHub.Tests;

public sealed class ExportWriterTests
{
    private static readonly OrderRow[] SampleRows =
    [
        new(1, "ORD-000001", "Alice, \"Jr.\"", "alice@example.com", "Paid", "North", 125.50m, new DateTimeOffset(2026, 6, 15, 10, 30, 0, TimeSpan.Zero)),
        new(2, "ORD-000002", "Bruno Santos", "bruno@example.com", "Delivered", "South", 999.99m, new DateTimeOffset(2026, 6, 16, 14, 0, 0, TimeSpan.Zero))
    ];

    [Fact]
    public async Task CsvWriter_WritesHeadersAndEscapesSpecialCharacters()
    {
        var path = Path.Combine(Path.GetTempPath(), $"exporthub-test-{Guid.NewGuid():N}.csv");
        try
        {
            await using (var writer = ExportWriterFactory.Create(ExportFormat.Csv, path))
            {
                await writer.WriteBatchAsync(SampleRows, CancellationToken.None);
                await writer.CompleteAsync(CancellationToken.None);
            }

            var lines = await File.ReadAllLinesAsync(path);
            Assert.Equal(3, lines.Length);
            Assert.Equal("OrderNumber,CustomerName,CustomerEmail,Status,Region,TotalAmount,CreatedAt", lines[0]);
            Assert.Contains("\"Alice, \"\"Jr.\"\"\"", lines[1]);
            Assert.Contains("125.50", lines[1]);
            Assert.Contains("Bruno Santos", lines[2]);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public async Task XlsxWriter_CreatesValidWorkbookWithExpectedRows()
    {
        var path = Path.Combine(Path.GetTempPath(), $"exporthub-test-{Guid.NewGuid():N}.xlsx");
        try
        {
            await using (var writer = ExportWriterFactory.Create(ExportFormat.Xlsx, path))
            {
                await writer.WriteBatchAsync(SampleRows, CancellationToken.None);
                await writer.CompleteAsync(CancellationToken.None);
            }

            using var workbook = new XLWorkbook(path);
            var sheet = workbook.Worksheet("Orders");
            Assert.Equal("OrderNumber", sheet.Cell(1, 1).GetString());
            Assert.Equal("ORD-000001", sheet.Cell(2, 1).GetString());
            Assert.Equal(125.50m, sheet.Cell(2, 6).GetValue<decimal>());
            Assert.Equal("ORD-000002", sheet.Cell(3, 1).GetString());
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }
}
