using System.Globalization;
using System.IO.Compression;
using System.Xml;
using System.Xml.Linq;
using Coglatas.Application.Forms.SurveyManagement;

namespace Coglatas.Web.Controllers;

internal static class AqRosterWorkbook
{
    private const int MaximumParts = 64;
    private const int MaximumPartBytes = 256 * 1024;
    private const int MaximumExpandedBytes = 2 * 1024 * 1024;
    private const int MaximumSharedStrings = 1024;
    private const int MaximumCellCharacters = 200;
    private const int MaximumWorksheetRow = 1_048_576;
    private const string RelationshipPrefix = "http://schemas.openxmlformats.org/officeDocument/2006/relationships/";
    private static readonly XNamespace Spreadsheet = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private static readonly XNamespace DocumentRelationships = RelationshipPrefix.TrimEnd('/');
    private static readonly XNamespace PackageRelationships = "http://schemas.openxmlformats.org/package/2006/relationships";
    private static readonly XNamespace ContentTypes = "http://schemas.openxmlformats.org/package/2006/content-types";

    public static IReadOnlyList<AqRosterCells> Read(Stream input, IReadOnlyList<string> columns, CancellationToken cancellationToken)
    {
        using var package = new ZipArchive(input, ZipArchiveMode.Read, leaveOpen: true);
        if (package.Entries.Count > MaximumParts)
            throw Unsupported();

        var parts = new Dictionary<string, ZipArchiveEntry>(StringComparer.Ordinal);
        long expanded = 0;
        foreach (var entry in package.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (entry.Length > MaximumPartBytes || !parts.TryAdd(entry.FullName, entry))
                throw Unsupported();
            expanded += entry.Length;
            if (expanded > MaximumExpandedBytes)
                throw Unsupported();
        }

        const string workbookPart = "xl/workbook.xml";
        var manifest = ReadPart(parts, "[Content_Types].xml", ContentTypes + "Types");
        if (!manifest.Elements(ContentTypes + "Override").Any(item =>
            (string?)item.Attribute("PartName") == "/" + workbookPart
            && (string?)item.Attribute("ContentType") == "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml"))
            throw Unsupported();

        var relationships = new Dictionary<string, XElement>(StringComparer.Ordinal);
        foreach (var path in parts.Keys.Where(path => path.EndsWith(".rels", StringComparison.Ordinal)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var part = ReadPart(parts, path, PackageRelationships + "Relationships");
            if (part.Elements().Any(item => (string?)item.Attribute("TargetMode") is not (null or "Internal")))
                throw Unsupported();
            relationships.Add(path, part);
        }

        if (!relationships.TryGetValue("_rels/.rels", out var rootRelationships)
            || !OfType(rootRelationships, "officeDocument").Any(item =>
                (string?)item.Attribute("Target") is workbookPart or "/xl/workbook.xml")
            || !relationships.TryGetValue("xl/_rels/workbook.xml.rels", out var workbookRelationships))
            throw Unsupported();

        var workbook = ReadPart(parts, workbookPart, Spreadsheet + "workbook");
        var sheets = workbook.Element(Spreadsheet + "sheets")?.Elements(Spreadsheet + "sheet").Take(2).ToArray();
        if (sheets is not { Length: 1 } || workbook.Element(Spreadsheet + "externalReferences") is not null
            || (string?)sheets[0].Attribute(DocumentRelationships + "id") is not { Length: > 0 } sheetId)
            throw Unsupported();

        var sheetsById = OfType(workbookRelationships, "worksheet")
            .Where(item => (string?)item.Attribute("Id") == sheetId).Take(2).ToArray();
        if (sheetsById.Length != 1)
            throw Unsupported();
        const string worksheetPrefix = "xl/worksheets/";
        var sheetPath = ReadTarget(sheetsById[0]);
        if (!sheetPath.StartsWith(worksheetPrefix, StringComparison.Ordinal) || !IsWorksheetFile(sheetPath[worksheetPrefix.Length..]))
            throw Unsupported();
        var sharedRelations = OfType(workbookRelationships, "sharedStrings").Take(2).ToArray();
        const string sharedStringsPart = "xl/sharedStrings.xml";
        if (sharedRelations.Length > 1 || (sharedRelations.Length == 1 && ReadTarget(sharedRelations[0]) != sharedStringsPart))
            throw Unsupported();
        string[] shared = sharedRelations.Length == 0 ? [] : ReadPart(parts, sharedStringsPart, Spreadsheet + "sst")
            .Elements(Spreadsheet + "si").Take(MaximumSharedStrings + 1).Select(ReadText).ToArray();
        if (shared.Length > MaximumSharedStrings)
            throw Unsupported();

        var sheet = ReadPart(parts, sheetPath, Spreadsheet + "worksheet");
        return ReadRows(sheet, shared, columns, cancellationToken);
    }

    private static IReadOnlyList<AqRosterCells> ReadRows(
        XElement sheet, string[] shared, IReadOnlyList<string> columns, CancellationToken cancellationToken)
    {
        var data = sheet.Element(Spreadsheet + "sheetData") ?? throw Unsupported();
        var rows = new List<AqRosterCells>();
        var priorRow = 0;
        foreach (var element in data.Elements())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (element.Name != Spreadsheet + "row"
                || !TryNumber((string?)element.Attribute("r"), out var row)
                || row <= priorRow || row > MaximumWorksheetRow)
                throw Unsupported();
            var fields = ReadCells(element, row, shared);
            if (priorRow == 0)
            {
                if (row != 1 || !fields.SequenceEqual(columns))
                    throw Unsupported();
            }
            else if (fields.Any(value => !string.IsNullOrEmpty(value)))
            {
                rows.Add(new(row, fields));
                if (rows.Count > AqRosterRowNormalizer.MaximumRows)
                    break;
            }
            priorRow = row;
        }
        if (priorRow == 0)
            throw Unsupported();
        return rows;
    }

    private static string?[] ReadCells(XElement row, int rowNumber, string[] shared)
    {
        var fields = new string?[4];
        var priorColumn = -1;
        foreach (var cell in row.Elements())
        {
            var reference = (string?)cell.Attribute("r");
            if (cell.Name != Spreadsheet + "c" || reference is not { Length: >= 2 }
                || reference[0] is < 'A' or > 'D'
                || !TryNumber(reference[1..], out var referencedRow) || referencedRow != rowNumber
                || reference[0] - 'A' <= priorColumn
                || cell.Element(Spreadsheet + "f") is not null)
                throw Unsupported();
            priorColumn = reference[0] - 'A';
            fields[priorColumn] = (string?)cell.Attribute("t") switch
            {
                "inlineStr" => ReadText(cell.Element(Spreadsheet + "is") ?? throw Unsupported()),
                "s" when TryNumber(cell.Element(Spreadsheet + "v")?.Value, out var index) && index < shared.Length => shared[index],
                null or "n" when !cell.HasElements => null,
                _ => throw Unsupported(),
            };
        }
        return fields;
    }

    private static string ReadText(XElement item)
    {
        if (item.Elements().Any(node => node.Name != Spreadsheet + "t" && node.Name != Spreadsheet + "r"))
            throw Unsupported();
        var text = string.Concat(item.Elements().Select(node => node.Name == Spreadsheet + "t"
            ? ReadTextValue(node) : ReadTextValue(node.Element(Spreadsheet + "t"))));
        return text.Length <= MaximumCellCharacters ? text : throw Unsupported();
    }

    private static string ReadTextValue(XElement? element) =>
        element is { HasElements: false } ? element.Value : throw Unsupported();

    private static string ReadTarget(XElement relationship)
    {
        var target = (string?)relationship.Attribute("Target") ?? throw Unsupported();
        return target.StartsWith('/') ? target[1..] : "xl/" + target;
    }

    private static bool IsWorksheetFile(string name) => name.Length is > 4 and <= 80 && name.EndsWith(".xml", StringComparison.Ordinal)
        && name[..^4].All(character => char.IsAsciiLetterOrDigit(character) || character is '_' or '-');

    private static IEnumerable<XElement> OfType(XElement relationships, string type) =>
        relationships.Elements(PackageRelationships + "Relationship")
            .Where(item => (string?)item.Attribute("Type") == RelationshipPrefix + type);

    private static XElement ReadPart(Dictionary<string, ZipArchiveEntry> parts, string path, XName expected)
    {
        if (!parts.TryGetValue(path, out var entry))
            throw Unsupported();
        using var input = entry.Open();
        var buffer = new byte[checked((int)entry.Length + 1)];
        var count = input.ReadAtLeast(buffer, buffer.Length, false);
        if (count != entry.Length)
            throw Unsupported();

        using var content = new MemoryStream(buffer, 0, count, writable: false);
        using var xml = XmlReader.Create(content, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = MaximumPartBytes,
        });
        var document = XDocument.Load(xml);
        return document.Root is { } root && root.Name == expected ? root : throw Unsupported();
    }

    private static bool TryNumber(string? value, out int number) =>
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out number);

    private static InvalidDataException Unsupported() => new("The workbook is outside the supported AQ roster format.");
}
