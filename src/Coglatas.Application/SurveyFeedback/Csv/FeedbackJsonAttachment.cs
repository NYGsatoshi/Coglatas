using System.Text.Json;

namespace Coglatas.Application.SurveyFeedback.Csv;

internal sealed class FeedbackJsonAttachment : IFeedbackExportAttachment
{
    private readonly Utf8JsonWriter writer;
    private readonly IReadOnlyList<string> columns;

    public FeedbackJsonAttachment(MemoryStream output, string mode, IReadOnlyList<string> columns)
    {
        this.columns = columns;
        writer = new Utf8JsonWriter(output);
        writer.WriteStartObject();
        writer.WriteNumber("schemaVersion", 1);
        writer.WriteString("mode", mode);
        writer.WriteString("timeZone", "UTC");
        writer.WriteStartArray("columns");
        foreach (var column in columns)
            writer.WriteStringValue(column);
        writer.WriteEndArray();
        writer.WriteStartArray("rows");
    }

    public bool TryWriteRow(FeedbackExportCell[] cells, string[] authorizedValues)
    {
        writer.WriteStartObject();
        for (var index = 0; index < columns.Count; index++)
        {
            writer.WritePropertyName(columns[index]);
            switch (cells[index].Kind)
            {
                case JsonValueKind.String:
                    writer.WriteStringValue(authorizedValues[index]);
                    break;
                case JsonValueKind.Null:
                    writer.WriteNullValue();
                    break;
                default:
                    writer.WriteRawValue(authorizedValues[index]);
                    break;
            }
        }
        writer.WriteEndObject();
        return writer.BytesCommitted + writer.BytesPending <= FeedbackCsvFormatter.MaxBytes;
    }

    public bool TryComplete()
    {
        writer.WriteEndArray();
        writer.WriteEndObject();
        writer.Flush();
        return writer.BytesCommitted <= FeedbackCsvFormatter.MaxBytes;
    }

    public void Dispose() => writer.Dispose();
}
