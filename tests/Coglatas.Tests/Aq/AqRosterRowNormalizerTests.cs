using Coglatas.Application.Forms.SurveyManagement;

namespace Coglatas.Tests.Aq;

public sealed class AqRosterRowNormalizerTests
{
    [Fact]
    public void PreservesRowNumbersAndMapsBlankCellsAcrossSources()
    {
        var presentationId = Guid.NewGuid();
        var personRef = Guid.NewGuid();
        var presentation = presentationId.ToString("D");
        AqRosterCells[] records =
        [
            new(2, [presentation, "reviewer", personRef.ToString("D"), ""]),
            new(4, [presentation, "presenter", null, "synthetic-pending"]),
            new(5, [presentation, "presenter", personRef.ToString("D"), "synthetic-pending"]),
            new(7, [presentation, "reviewer", "unknown-person", null]),
            new(9, [presentation, "presenter", null]),
        ];

        var result = Assert.IsType<AqRosterNormalizedRows>(AqRosterRowNormalizer.Normalize(records, CancellationToken.None));

        Assert.Equal<AqRosterInput>(
            [new(2, presentationId, "reviewer", personRef, null), new(4, presentationId, "presenter", null, "synthetic-pending")],
            result.Rows);
        Assert.Equal<AqRosterDiagnostic>(
            [new(5, "InvalidRosterRow"), new(7, "InvalidPersonReference"), new(9, "InvalidRosterRow")], result.Diagnostics);
    }

    [Fact]
    public void CountsDiagnosticsTowardsTheSameDataRowLimit()
    {
        var presentation = Guid.NewGuid().ToString("D");
        var records = Enumerable.Range(2, AqRosterRowNormalizer.MaximumRows)
            .Select(row => new AqRosterCells(row, [presentation, "presenter", null, row == 2 ? null : "synthetic-pending"]))
            .ToArray();
        var accepted = Assert.IsType<AqRosterNormalizedRows>(AqRosterRowNormalizer.Normalize(records, CancellationToken.None));
        Assert.Equal(AqRosterRowNormalizer.MaximumRows - 1, accepted.Rows.Count);
        Assert.Equal(new AqRosterDiagnostic(2, "InvalidRosterRow"), Assert.Single(accepted.Diagnostics));

        var excess = records.Append(new(100, [presentation, "reviewer", null, null]));
        Assert.Null(AqRosterRowNormalizer.Normalize(excess, CancellationToken.None));
    }
}
