namespace Coglatas.Application.Forms.SurveyManagement;

public sealed record AqRosterCells(int Row, IReadOnlyList<string?>? Values);

public sealed record AqRosterNormalizedRows(
    IReadOnlyList<AqRosterInput> Rows,
    IReadOnlyList<AqRosterDiagnostic> Diagnostics);

public static class AqRosterRowNormalizer
{
    public const int MaximumRows = 64;

    public static AqRosterNormalizedRows? Normalize(IEnumerable<AqRosterCells> source, CancellationToken cancellationToken)
    {
        var rows = new List<AqRosterInput>();
        var diagnostics = new List<AqRosterDiagnostic>();
        foreach (var (row, fields) in source)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (rows.Count + diagnostics.Count == MaximumRows)
                return null;

            if (fields is not { Count: 4 } || !Guid.TryParseExact(fields[0], "D", out var presentationId)
                || presentationId == Guid.Empty || fields[1] is not { } role || role is not ("presenter" or "reviewer")
                || (string.IsNullOrEmpty(fields[2]) == string.IsNullOrEmpty(fields[3])))
            {
                diagnostics.Add(new(row, "InvalidRosterRow"));
                continue;
            }

            Guid? personRef = null;
            if (!string.IsNullOrEmpty(fields[2]))
            {
                if (!Guid.TryParseExact(fields[2], "D", out var parsed))
                {
                    diagnostics.Add(new(row, "InvalidPersonReference"));
                    continue;
                }
                personRef = parsed;
            }

            rows.Add(new(row, presentationId, role, personRef, string.IsNullOrEmpty(fields[3]) ? null : fields[3]));
        }

        return new(rows, diagnostics);
    }
}
