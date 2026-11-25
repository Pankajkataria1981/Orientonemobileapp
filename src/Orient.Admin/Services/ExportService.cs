using System.Globalization;
using System.Text;
using ClosedXML.Excel;
using MigraDoc.DocumentObjectModel;
using MigraDoc.DocumentObjectModel.Tables;
using MigraDoc.Rendering;
using Orient.Admin.Data;

namespace Orient.Admin.Services;

/// <summary>Tabular data for display and export (column keys are stable, headers are display text).</summary>
public sealed class ReportTable
{
    public string Title { get; set; } = "";
    public string? Subtitle { get; set; }
    public List<ReportColumn> Columns { get; } = new();
    public List<object?[]> Rows { get; } = new();
    public List<string> Notes { get; } = new();

    public ReportTable Col(string key, string header, string? format = null, bool numeric = false)
    {
        Columns.Add(new ReportColumn(key, header, format, numeric));
        return this;
    }

    public static string FormatCell(object? v, string? format)
    {
        return v switch
        {
            null => "",
            DateTime d when format is not null => d.ToString(format, CultureInfo.InvariantCulture),
            DateTime d => d.TimeOfDay == TimeSpan.Zero ? d.ToString("dd-MMM-yyyy", CultureInfo.InvariantCulture) : d.ToString("dd-MMM-yyyy HH:mm", CultureInfo.InvariantCulture),
            bool b => b ? "Yes" : "No",
            decimal m when format is not null => m.ToString(format, CultureInfo.InvariantCulture),
            double m when format is not null => m.ToString(format, CultureInfo.InvariantCulture),
            IFormattable f => f.ToString(format, CultureInfo.InvariantCulture),
            _ => v.ToString() ?? ""
        };
    }
}

public sealed record ReportColumn(string Key, string Header, string? Format, bool Numeric);

public enum ExportFormat { Csv, Excel, Pdf }

/// <summary>CSV (hand-written, formula-injection safe), Excel (ClosedXML, MIT) and PDF (PDFsharp-MigraDoc, MIT) exports.</summary>
public sealed class ExportService(PortalAudit audit, DataAccessLogger accessLog, BrandingService branding)
{
    static ExportService()
    {
        // PDFsharp 6 (core build) needs a font source; on Windows servers use the installed fonts.
        try { PdfSharp.Fonts.GlobalFontSettings.UseWindowsFontsUnderWindows = true; } catch { /* already set */ }
    }

    public static bool TryParse(string? s, out ExportFormat f)
    {
        switch ((s ?? "").ToLowerInvariant())
        {
            case "csv": f = ExportFormat.Csv; return true;
            case "xlsx": case "excel": f = ExportFormat.Excel; return true;
            case "pdf": f = ExportFormat.Pdf; return true;
            default: f = ExportFormat.Csv; return false;
        }
    }

    /// <summary>Builds the file, writes the audit row (Export) and the data-access log.</summary>
    public async Task<(byte[] Content, string ContentType, string FileName)> ExportAsync(ReportTable table, ExportFormat format,
        string reportKey, int? subjectEmployeeId, string filterDescription, CancellationToken ct)
    {
        var safeName = new string(reportKey.Where(c => char.IsLetterOrDigit(c) || c == '-').ToArray());
        var stamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmm", CultureInfo.InvariantCulture);
        (byte[] bytes, string type, string ext) result = format switch
        {
            ExportFormat.Excel => (Excel(table), "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", "xlsx"),
            ExportFormat.Pdf => (Pdf(table, (await branding.GetAsync(ct)).CompanyName), "application/pdf", "pdf"),
            _ => (Csv(table), "text/csv; charset=utf-8", "csv")
        };
        await audit.WriteAsync("ReportExported", "Report", reportKey, null,
            new { Format = result.ext, Rows = table.Rows.Count, Filters = filterDescription }, ct);
        await accessLog.LogAsync("Export", subjectEmployeeId, "Report", reportKey, $"{result.ext}; rows={table.Rows.Count}; {filterDescription}", ct);
        return (result.bytes, result.type, $"{safeName}-{stamp}.{result.ext}");
    }

    public static byte[] Csv(ReportTable t)
    {
        var sb = new StringBuilder();
        sb.AppendLine(string.Join(",", t.Columns.Select(c => Escape(c.Header))));
        foreach (var r in t.Rows)
            sb.AppendLine(string.Join(",", r.Select((v, i) => Escape(ReportTable.FormatCell(v, t.Columns[i].Format)))));
        var preamble = Encoding.UTF8.GetPreamble();   // BOM so Excel opens Hindi text correctly
        var body = Encoding.UTF8.GetBytes(sb.ToString());
        return preamble.Concat(body).ToArray();
    }

    private static string Escape(string s)
    {
        // Neutralise spreadsheet formula injection (=, +, -, @, tab, CR at the start of a cell).
        if (s.Length > 0 && "=+-@\t\r".Contains(s[0]) && !double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out _))
            s = "'" + s;
        return s.IndexOfAny(new[] { ',', '"', '\n', '\r' }) >= 0 ? "\"" + s.Replace("\"", "\"\"") + "\"" : s;
    }

    public static byte[] Excel(ReportTable t)
    {
        using var wb = new XLWorkbook();
        var name = new string(t.Title.Where(c => !"[]:*?/\\".Contains(c)).Take(31).ToArray());
        var ws = wb.Worksheets.Add(string.IsNullOrWhiteSpace(name) ? "Report" : name);
        ws.Cell(1, 1).Value = t.Title;
        ws.Cell(1, 1).Style.Font.Bold = true;
        ws.Cell(1, 1).Style.Font.FontSize = 14;
        var row = 2;
        if (!string.IsNullOrEmpty(t.Subtitle)) { ws.Cell(row, 1).Value = t.Subtitle; row++; }
        ws.Cell(row, 1).Value = "Generated (UTC): " + DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
        row += 2;
        var header = row;
        for (var c = 0; c < t.Columns.Count; c++)
        {
            var cell = ws.Cell(header, c + 1);
            cell.Value = t.Columns[c].Header;
            cell.Style.Font.Bold = true;
            cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#0B2A4A");
            cell.Style.Font.FontColor = XLColor.White;
        }
        foreach (var r in t.Rows)
        {
            row++;
            for (var c = 0; c < t.Columns.Count; c++)
            {
                var v = r[c];
                var cell = ws.Cell(row, c + 1);
                switch (v)
                {
                    case null: break;
                    case DateTime d: cell.Value = d; cell.Style.DateFormat.Format = d.TimeOfDay == TimeSpan.Zero ? "dd-mmm-yyyy" : "dd-mmm-yyyy hh:mm"; break;
                    case bool b: cell.Value = b ? "Yes" : "No"; break;
                    case int or long or short or byte or decimal or double or float:
                        cell.Value = Convert.ToDouble(v, CultureInfo.InvariantCulture); break;
                    default:
                        var s = v.ToString() ?? "";
                        cell.Value = s.Length > 0 && "=+-@".Contains(s[0]) ? "'" + s : s;
                        break;
                }
            }
        }
        foreach (var n in t.Notes) { row += 2; ws.Cell(row, 1).Value = n; ws.Cell(row, 1).Style.Font.Italic = true; }
        if (t.Rows.Count > 0) ws.Range(header, 1, header + t.Rows.Count, t.Columns.Count).SetAutoFilter();
        ws.SheetView.FreezeRows(header);
        ws.Columns(1, t.Columns.Count).AdjustToContents(1, Math.Min(row, 500), 8, 60);
        using var ms = new MemoryStream();
        wb.SaveAs(ms);
        return ms.ToArray();
    }

    public static byte[] Pdf(ReportTable t, string company)
    {
        var doc = new Document();
        doc.Info.Title = t.Title;
        var style = doc.Styles["Normal"]!;
        style.Font.Name = "Arial";
        style.Font.Size = t.Columns.Count > 10 ? 6.5 : 8;
        var section = doc.AddSection();
        section.PageSetup = doc.DefaultPageSetup.Clone();
        section.PageSetup.PageFormat = PageFormat.A4;
        section.PageSetup.Orientation = t.Columns.Count > 6 ? Orientation.Landscape : Orientation.Portrait;
        section.PageSetup.LeftMargin = section.PageSetup.RightMargin = Unit.FromCentimeter(1.2);
        section.PageSetup.TopMargin = section.PageSetup.BottomMargin = Unit.FromCentimeter(1.2);

        var h = section.AddParagraph(company);
        h.Format.Font.Size = 9; h.Format.Font.Color = Colors.Gray;
        var title = section.AddParagraph(t.Title);
        title.Format.Font.Size = 14; title.Format.Font.Bold = true; title.Format.SpaceAfter = 2;
        if (!string.IsNullOrEmpty(t.Subtitle)) section.AddParagraph(t.Subtitle).Format.Font.Size = 8;
        var gen = section.AddParagraph("Generated (UTC) " + DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) + " · rows: " + t.Rows.Count);
        gen.Format.Font.Size = 7; gen.Format.SpaceAfter = 6;

        var pageWidth = (section.PageSetup.Orientation == Orientation.Landscape ? 29.7 : 21.0) - 2.4;
        var table = section.AddTable();
        table.Borders.Width = 0.25;
        table.Borders.Color = Colors.LightGray;
        var colWidth = Unit.FromCentimeter(pageWidth / Math.Max(1, t.Columns.Count));
        foreach (var c in t.Columns)
        {
            var col = table.AddColumn(colWidth);
            col.Format.Alignment = c.Numeric ? ParagraphAlignment.Right : ParagraphAlignment.Left;
        }
        var hr = table.AddRow();
        hr.HeadingFormat = true;
        hr.Shading.Color = new Color(11, 42, 74);
        hr.Format.Font.Color = Colors.White;
        hr.Format.Font.Bold = true;
        for (var i = 0; i < t.Columns.Count; i++) hr.Cells[i].AddParagraph(t.Columns[i].Header);
        var alt = false;
        foreach (var r in t.Rows)
        {
            var row = table.AddRow();
            if (alt) row.Shading.Color = new Color(243, 246, 249);
            alt = !alt;
            for (var i = 0; i < t.Columns.Count; i++)
            {
                var s = ReportTable.FormatCell(r[i], t.Columns[i].Format);
                row.Cells[i].AddParagraph(s.Length > 300 ? s[..300] + "…" : s);
            }
        }
        foreach (var n in t.Notes) { var p = section.AddParagraph(n); p.Format.SpaceBefore = 6; p.Format.Font.Italic = true; }

        var renderer = new PdfDocumentRenderer { Document = doc };
        renderer.RenderDocument();
        using var ms = new MemoryStream();
        renderer.PdfDocument.Save(ms, false);
        return ms.ToArray();
    }
}
