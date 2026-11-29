using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Xml;

namespace Coglatas.Application.SurveyFeedback.Csv;

internal sealed class FeedbackXlsxAttachment : IFeedbackExportAttachment
{
    private const int MaximumCellCharacters = 32_767;
    private const string MainNamespace = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private const string XmlNamespace = "http://www.w3.org/XML/1998/namespace";
    private static readonly DateTimeOffset EntryTimestamp = new(1980, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private readonly MemoryStream _output;
    private readonly ZipArchive _archive;
    private readonly XmlWriter _sheet;
    private int _rowNumber;
    private bool _disposed;

    public FeedbackXlsxAttachment(MemoryStream output, IReadOnlyList<string> columns)
    {
        _output = output;
        _archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true);
        WritePart("[Content_Types].xml", """
            <Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">
              <Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/>
              <Default Extension="xml" ContentType="application/xml"/>
              <Override PartName="/xl/workbook.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml"/>
              <Override PartName="/xl/worksheets/sheet1.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml"/>
            </Types>
            """);
        WritePart("_rels/.rels", """
            <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
              <Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="xl/workbook.xml"/>
            </Relationships>
            """);
        WritePart("xl/workbook.xml", """
            <workbook xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main"
                      xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships">
              <sheets><sheet name="Feedback" sheetId="1" r:id="rId1"/></sheets>
            </workbook>
            """);
        WritePart("xl/_rels/workbook.xml.rels", """
            <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
              <Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet" Target="worksheets/sheet1.xml"/>
            </Relationships>
            """);

        _sheet = XmlWriter.Create(OpenPart("xl/worksheets/sheet1.xml"), new XmlWriterSettings
        {
            Encoding = new UTF8Encoding(false), CloseOutput = true, NewLineHandling = NewLineHandling.Entitize
        });
        _sheet.WriteStartElement("worksheet", MainNamespace);
        _sheet.WriteStartElement("sheetData", MainNamespace);
        var header = columns.Select(column => new FeedbackExportCell(column, JsonValueKind.String)).ToArray();
        WriteRow(header, columns);
    }

    public bool TryWriteRow(FeedbackExportCell[] cells, string[] authorizedValues)
    {
        if (authorizedValues.Any(value => value.Length > MaximumCellCharacters))
            return false;

        WriteRow(cells, authorizedValues);
        return _output.Length <= FeedbackCsvFormatter.MaxBytes;
    }

    public bool TryComplete()
    {
        _sheet.WriteEndElement();
        _sheet.WriteEndElement();
        Dispose();
        return _output.Length <= FeedbackCsvFormatter.MaxBytes;
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        try
        {
            _sheet.Dispose();
        }
        finally
        {
            _archive.Dispose();
        }
    }

    private Stream OpenPart(string path)
    {
        var part = _archive.CreateEntry(path, CompressionLevel.Fastest);
        part.LastWriteTime = EntryTimestamp;
        return part.Open();
    }

    private void WritePart(string path, string text)
    {
        using var part = OpenPart(path);
        part.Write(Encoding.UTF8.GetBytes(text));
    }

    private void WriteRow(IReadOnlyList<FeedbackExportCell> cells, IReadOnlyList<string> values)
    {
        var row = (++_rowNumber).ToString(CultureInfo.InvariantCulture);
        _sheet.WriteStartElement("row", MainNamespace);
        _sheet.WriteAttributeString("r", row);
        for (var index = 0; index < cells.Count; index++)
        {
            _sheet.WriteStartElement("c", MainNamespace);
            _sheet.WriteAttributeString("r", (char)('A' + index) + row);
            WriteCell(cells[index].Kind, values[index]);
            _sheet.WriteEndElement();
        }
        _sheet.WriteEndElement();
    }

    private void WriteCell(JsonValueKind kind, string value)
    {
        switch (kind)
        {
            case JsonValueKind.Null:
                return;
            case JsonValueKind.True:
            case JsonValueKind.False:
                _sheet.WriteAttributeString("t", "b");
                _sheet.WriteElementString("v", MainNamespace, kind == JsonValueKind.True ? "1" : "0");
                return;
            case JsonValueKind.Number when HasSpreadsheetPrecision(value):
                _sheet.WriteElementString("v", MainNamespace, value);
                return;
            default:
                WriteTextCell(value);
                return;
        }
    }

    private void WriteTextCell(string value)
    {
        // Inline strings preserve user text without creating a formula cell.
        _sheet.WriteAttributeString("t", "inlineStr");
        _sheet.WriteStartElement("is", MainNamespace);
        _sheet.WriteStartElement("t", MainNamespace);
        _sheet.WriteAttributeString("xml", "space", XmlNamespace, "preserve");
        _sheet.WriteString(EscapeSpreadsheetText(value));
        _sheet.WriteEndElement();
        _sheet.WriteEndElement();
    }

    private static bool HasSpreadsheetPrecision(string value) =>
        value.TrimStart('-').Replace(".", "", StringComparison.Ordinal).Trim('0').Length <= 15;

    private static string EscapeSpreadsheetText(string value)
    {
        var outputText = new StringBuilder(value.Length);
        for (var index = 0; index < value.Length; index++)
        {
            var character = value[index];
            if (char.IsSurrogatePair(value, index))
            {
                outputText.Append(character).Append(value[++index]);
            }
            else if (StartsWithSpreadsheetEscape(value.AsSpan(index)))
            {
                outputText.Append("_x005F_");
            }
            else if (XmlConvert.IsXmlChar(character))
            {
                outputText.Append(character);
            }
            else
            {
                outputText.Append("_x").Append(((int)character).ToString("X4", CultureInfo.InvariantCulture)).Append('_');
            }
        }
        return outputText.ToString();
    }

    private static bool StartsWithSpreadsheetEscape(ReadOnlySpan<char> text) =>
        text.Length >= 7 && text[0] == '_' && text[1] is 'x' or 'X' && text[6] == '_' &&
        Uri.IsHexDigit(text[2]) && Uri.IsHexDigit(text[3]) && Uri.IsHexDigit(text[4]) && Uri.IsHexDigit(text[5]);
}
