using System.Globalization;
using System.Text;

namespace Coglatas.Application.Common;

public static class A4PdfDocument
{
    private const int FirstPageObject = 6;
    private static readonly Encoding StrictAscii = Encoding.GetEncoding(
        "us-ascii", EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);

    public static byte[] Create(IReadOnlyList<string> drawingPages, bool includeMonospaceFont = false)
    {
        using var document = new MemoryStream();
        var offsets = new List<long> { 0 };

        void Write(string text) => document.Write(Encoding.ASCII.GetBytes(text));
        void WriteObject(string body)
        {
            offsets.Add(document.Position);
            Write(FormattableString.Invariant($"{offsets.Count - 1} 0 obj\n{body}\nendobj\n"));
        }

        Write("%PDF-1.4\n");
        WriteObject("<< /Type /Catalog /Pages 2 0 R >>");
        var pageReferences = string.Join(' ', Enumerable.Range(0, drawingPages.Count)
            .Select(page => FormattableString.Invariant($"{FirstPageObject + page * 2} 0 R")));
        WriteObject(FormattableString.Invariant($"<< /Type /Pages /Count {drawingPages.Count} /Kids [{pageReferences}] >>"));
        // PDF readers supply the standard Japanese CJK font mapping.
        WriteObject("<< /Type /Font /Subtype /Type0 /BaseFont /HeiseiKakuGo-W5 /Encoding /UniJIS-UTF16-H /DescendantFonts [4 0 R] >>");
        WriteObject("<< /Type /Font /Subtype /CIDFontType0 /BaseFont /HeiseiKakuGo-W5 /CIDSystemInfo << /Registry (Adobe) /Ordering (Japan1) /Supplement 5 >> /FontDescriptor 5 0 R /DW 1000 >>");
        // Metrics for the predefined HeiseiKakuGo-W5 font from iText 5.5.13.4 HeiseiKakuGo-W5.properties.
        WriteObject("<< /Type /FontDescriptor /FontName /HeiseiKakuGo-W5 /Flags 4 /FontBBox [-92 -250 1010 922] " +
            "/ItalicAngle 0 /Ascent 880 /Descent -120 /CapHeight 880 /StemV 93 >>");

        var monospaceFont = includeMonospaceFont
            ? FormattableString.Invariant($" /F2 {FirstPageObject + drawingPages.Count * 2} 0 R")
            : string.Empty;
        for (var page = 0; page < drawingPages.Count; page++)
        {
            var contentObject = FirstPageObject + page * 2 + 1;
            var drawing = drawingPages[page];
            WriteObject(FormattableString.Invariant($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] /Resources << /Font << /F1 3 0 R{monospaceFont} >> >> /Contents {contentObject} 0 R >>"));
            WriteObject(FormattableString.Invariant($"<< /Length {drawing.Length} >>\nstream\n{drawing}endstream"));
        }
        if (includeMonospaceFont)
            WriteObject("<< /Type /Font /Subtype /Type1 /BaseFont /Courier /Encoding /WinAnsiEncoding >>");

        var crossReference = document.Position;
        Write(FormattableString.Invariant($"xref\n0 {offsets.Count}\n0000000000 65535 f \n"));
        foreach (var offset in offsets.Skip(1))
            Write(offset.ToString("D10", CultureInfo.InvariantCulture) + " 00000 n \n");
        Write(FormattableString.Invariant($"trailer\n<< /Size {offsets.Count} /Root 1 0 R >>\nstartxref\n{crossReference}\n%%EOF\n"));
        return document.ToArray();
    }

    public static void AppendText(StringBuilder drawing, string text, int fontSize, int x, int y)
    {
        // Hex encoding ensures that text cannot become a PDF drawing operator.
        var hex = Convert.ToHexString(Encoding.BigEndianUnicode.GetBytes(text));
        drawing.Append(FormattableString.Invariant($"BT /F1 {fontSize} Tf 1 0 0 1 {x} {y} Tm <{hex}> Tj ET\n"));
    }

    public static void AppendMonospaceAsciiText(StringBuilder drawing, string text, int fontSize, int x, int y)
    {
        var hex = Convert.ToHexString(StrictAscii.GetBytes(text));
        drawing.Append(FormattableString.Invariant($"BT /F2 {fontSize} Tf 1 0 0 1 {x} {y} Tm <{hex}> Tj ET\n"));
    }
}
