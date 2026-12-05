using System.Text.Json;

namespace Coglatas.Application.SurveyFeedback.Csv;

internal sealed class FeedbackJsonAttachment : IFeedbackExportAttachment
{
    private readonly Utf8JsonWriter _writer;
    private readonly IReadOnlyList<string> _columns;

    public FeedbackJsonAttachment(MemoryStream output, string mode, IReadOnlyList<string> columns)
    {
        _columns = columns;
        _writer = new Utf8JsonWriter(output);
        _writer.WriteStartObject();
        _writer.WriteNumber("schemaVersion", 1);
        _writer.WriteString("mode", mode);
        _writer.WriteString("timeZone", "UTC");
        _writer.WriteStartArray("columns");
        foreach (var column in columns)
            _writer.WriteStringValue(column);
        _writer.WriteEndArray();
        _writer.WriteStartArray("rows");
    }

    public bool TryWriteRow(FeedbackExportCell[] cells, string[] authorizedValues)
    {
        _writer.WriteStartObject();
        for (var index = 0; index < _columns.Count; index++)
        {
            _writer.WritePropertyName(_columns[index]);
            switch (cells[index].Kind)
            {
                case JsonValueKind.String:
                    _writer.WriteStringValue(authorizedValues[index]);
                    break;
                case JsonValueKind.Null:
                    _writer.WriteNullValue();
                    break;
                default:
                    _writer.WriteRawValue(authorizedValues[index]);
                    break;
            }
        }
        _writer.WriteEndObject();
        return _writer.BytesCommitted + _writer.BytesPending <= FeedbackCsvFormatter.MaxBytes;
    }

    public bool TryComplete()
    {
        _writer.WriteEndArray();
        _writer.WriteEndObject();
        _writer.Flush();
        return _writer.BytesCommitted <= FeedbackCsvFormatter.MaxBytes;
    }

    public void Dispose() => _writer.Dispose();
}
