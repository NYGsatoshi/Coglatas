using System.Text;
using System.Text.Json;
using Coglatas.Application.Common;

namespace Coglatas.Application.SurveyFeedback.Csv;

internal sealed class FeedbackPdfAttachment : IFeedbackExportAttachment
{
    private const int Left = 40;
    private const int Top = 800;
    private const int Bottom = 45;
    private const int LineHeight = 15;
    private const int TextSize = 10;
    // A full-width glyph can occupy the entire font size.
    private const int CharactersPerLine = 50;

    private readonly MemoryStream _output;
    private readonly string _mode;
    private readonly IReadOnlyList<string> _columns;
    private readonly List<string> _pages = [];
    private readonly StringBuilder _drawing = new();
    private int _drawingBytes;
    private int _rowCount;
    private int _y = Top;

    public FeedbackPdfAttachment(MemoryStream output, string mode, IReadOnlyList<string> columns)
    {
        _output = output;
        _mode = mode;
        _columns = columns;
        StartPage();
    }

    public bool TryWriteRow(FeedbackExportCell[] cells, string[] authorizedValues)
    {
        if (!WriteLine(FormattableString.Invariant($"Row {++_rowCount}")))
            return false;

        for (var index = 0; index < _columns.Count; index++)
        {
            var missing = cells[index].Kind == JsonValueKind.Null;
            var empty = cells[index].Kind == JsonValueKind.String && authorizedValues[index].Length == 0;
            var label = _columns[index] + (missing ? " (missing)" : empty ? " (empty text)" : string.Empty);
            if (!WriteLine(label))
                return false;
            if (missing || empty)
                continue;

            using var reader = new StringReader(authorizedValues[index]);
            while (reader.ReadLine() is { } logicalLine)
            {
                if (logicalLine.Length == 0 && !WriteLine(string.Empty))
                    return false;
                foreach (var runes in logicalLine.EnumerateRunes().Chunk(CharactersPerLine))
                {
                    var text = string.Concat(runes.Select(rune => Rune.IsControl(rune) ? " " : rune.ToString()));
                    if (!WriteLine(text))
                        return false;
                }
            }
        }

        return WriteLine(string.Empty);
    }

    public bool TryComplete()
    {
        if (_rowCount == 0 && !WriteLine("No rows"))
            return false;

        _pages.Add(_drawing.ToString());
        var document = A4PdfDocument.Create(_pages);
        if (document.Length > FeedbackCsvFormatter.MaxBytes)
            return false;
        _output.Write(document);
        return true;
    }

    public void Dispose() { }

    private void StartPage()
    {
        AppendLine("Presentation feedback export");
        AppendLine($"Schema 1 | {_mode} | UTC");
        if (_pages.Count == 0)
        {
            foreach (var line in string.Join(", ", _columns).Chunk(CharactersPerLine))
                AppendLine(new string(line));
        }
        _y -= LineHeight;
    }

    private bool WriteLine(string text)
    {
        if (_y < Bottom)
        {
            _pages.Add(_drawing.ToString());
            _drawing.Clear();
            _y = Top;
            StartPage();
        }

        AppendLine(text);
        return _drawingBytes <= FeedbackCsvFormatter.MaxBytes;
    }

    private void AppendLine(string text)
    {
        var length = _drawing.Length;
        A4PdfDocument.AppendText(_drawing, text, TextSize, Left, _y);
        _drawingBytes += _drawing.Length - length;
        _y -= LineHeight;
    }
}
