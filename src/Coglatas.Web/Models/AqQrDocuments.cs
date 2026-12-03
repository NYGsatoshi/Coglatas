using Coglatas.Application.Common;
using System.Text;
using Net.Codecrete.QrCodeGenerator;

namespace Coglatas.Web.Models;

public enum AqQrPrintLayout { Compact, Poster }

public static class AqQrDocuments
{
    public static byte[] Png(string surveyUrl) =>
        Encode(surveyUrl).ToPngBitmap(4, 8, QrCode.RgbColor(0, 0, 0), QrCode.RgbColor(255, 255, 255));

    public static byte[] Svg(string surveyUrl)
    {
        var svg = Encode(surveyUrl).ToSvgString(4, foreground: "#000000", background: "#ffffff");
        // Ship the self-contained element without the renderer's external DTD.
        return Encoding.UTF8.GetBytes(svg[svg.IndexOf("<svg ", StringComparison.Ordinal)..]);
    }

    public static byte[] Pdf(IReadOnlyList<(string Title, string SurveyUrl)> entries, AqQrPrintLayout layout)
    {
        var cardsPerPage = layout == AqQrPrintLayout.Poster ? 1 : 4;
        var pages = new List<string>();
        foreach (var cards in entries.Chunk(cardsPerPage))
        {
            var contents = new StringBuilder();
            for (var index = 0; index < cards.Length; index++)
                AppendCard(contents, cards[index].Title, cards[index].SurveyUrl, index, layout);
            pages.Add(contents.ToString());
        }
        return A4PdfDocument.Create(pages, includeMonospaceFont: layout == AqQrPrintLayout.Compact);
    }

    private static void AppendCard(StringBuilder drawing, string title, string url, int index, AqQrPrintLayout layout)
    {
        var poster = layout == AqQrPrintLayout.Poster;
        var x = poster ? 125 : index % 2 == 0 ? 40 : 315;
        var y = poster ? 230 : index < 2 ? 490 : 105;
        var (size, titleTop, titleWidth, fontSize, lineHeight) = poster
            ? (345, 740, 28, 12, 15)
            : (190, y + 311, 22, 10, 11);
        var qr = Encode(url);
        // Retain whole-point module sizing and use PDF coordinates for offsets.
        var step = Math.Floor((double)size / (qr.Size + 8));
        var inset = poster ? (size - step * (qr.Size + 8)) / 2d : 0;
        var left = x + inset + 4 * step;
        var bottom = y + inset + 4 * step;
        drawing.AppendLine("0 g");
        for (var row = 0; row < qr.Size; row++)
        {
            for (var column = 0; column < qr.Size; column++)
            {
                if (qr.GetModule(column, row))
                    drawing.Append(FormattableString.Invariant($"{left + column * step} {bottom + (qr.Size - 1 - row) * step} {step} {step} re\n"));
            }
        }
        drawing.AppendLine("f");
        var lineNumber = 0;
        foreach (var line in title.EnumerateRunes().Chunk(titleWidth))
        {
            var text = string.Concat(line.Select(rune => Rune.IsControl(rune) ? " " : rune.ToString()));
            A4PdfDocument.AppendText(drawing, text, fontSize, x, titleTop - lineNumber++ * lineHeight);
        }

        if (poster)
        {
            const int urlFontSize = 10;
            const int urlLineHeight = 14;
            const int urlLeft = 40;
            const int urlWidth = 510;
            // Place the public URL below the QR quiet zone. A glyph can occupy the full font size.
            var urlBaseline = y - 24;
            foreach (var line in url.EnumerateRunes().Chunk(urlWidth / urlFontSize))
            {
                var text = string.Concat(line.Select(rune => rune.ToString()));
                A4PdfDocument.AppendText(drawing, text, urlFontSize, urlLeft, urlBaseline);
                urlBaseline -= urlLineHeight;
            }
        }
        else
        {
            // Courier advances 4.2 points at 7 pt. Sixty characters fit in each compact column.
            var urlBaseline = y - 15;
            foreach (var line in url.Chunk(60))
            {
                A4PdfDocument.AppendMonospaceAsciiText(drawing, new string(line), 7, x, urlBaseline);
                urlBaseline -= 9;
            }
        }
    }

    private static QrCode Encode(string surveyUrl) => QrCode.EncodeText(surveyUrl, QrCode.Ecc.Medium);
}
