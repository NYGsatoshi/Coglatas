using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Coglatas.Web.Models;

namespace Coglatas.Tests.Aq;

[Trait("Feature", "AQ")]
public sealed class AqQrDocumentsTests
{
    [Fact]
    public void CompactBatchPrintsEveryFullUrlWithinItsCardAcrossPages()
    {
        var host = string.Join('.', Enumerable.Repeat(new string('a', 60), 4)) + ".example";
        var entries = Enumerable.Range(0, 5).Select(index =>
            ($"合成発表 {index}", $"https://{host}:8443/app/aq/surveys/{new string('b', 63)}{index}")).ToArray();
        var document = Encoding.ASCII.GetString(AqQrDocuments.Pdf(entries, AqQrPrintLayout.Compact));

        Assert.Contains("/Count 2", document, StringComparison.Ordinal);
        var lines = Regex.Matches(document, @"BT /F2 7 Tf 1 0 0 1 (\d+) (\d+) Tm <([0-9A-F]+)> Tj ET");
        var cards = lines.Chunk(6).ToArray();
        Assert.Equal(entries.Length, cards.Length);
        for (var index = 0; index < entries.Length; index++)
        {
            var card = cards[index];
            Assert.Equal(entries[index].Item2, string.Concat(card.Select(line =>
                Encoding.ASCII.GetString(Convert.FromHexString(line.Groups[3].Value)))));
            var x = index % 2 == 0 ? 40 : 315;
            var y = index % 4 < 2 ? 475 : 90;
            for (var row = 0; row < card.Length; row++)
            {
                Assert.Equal(x, int.Parse(card[row].Groups[1].Value, CultureInfo.InvariantCulture));
                Assert.Equal(y - row * 9, int.Parse(card[row].Groups[2].Value, CultureInfo.InvariantCulture));
                Assert.InRange(card[row].Groups[3].Length / 2, 1, 60);
            }
        }
    }

    [Fact]
    public void PosterPrintsFullPublicUrlBelowQrCode()
    {
        var host = string.Join('.', Enumerable.Repeat(new string('a', 60), 4)) + ".example";
        var url = $"https://{host}:8443/app/aq/surveys/{new string('b', 64)}";
        var document = Encoding.ASCII.GetString(AqQrDocuments.Pdf([("合成発表", url)], AqQrPrintLayout.Poster));

        var lines = Regex.Matches(document, @"BT /F1 10 Tf 1 0 0 1 (\d+) (\d+) Tm <([0-9A-F]+)> Tj ET");
        Assert.True(lines.Count > 1);
        Assert.Equal(url, string.Concat(lines.Select(line =>
            Encoding.BigEndianUnicode.GetString(Convert.FromHexString(line.Groups[3].Value)))));
        foreach (Match line in lines)
        {
            var x = int.Parse(line.Groups[1].Value, CultureInfo.InvariantCulture);
            var y = int.Parse(line.Groups[2].Value, CultureInfo.InvariantCulture);
            var textWidth = line.Groups[3].Length / 4 * 10;
            Assert.InRange(x, 40, 555);
            Assert.InRange(x + textWidth, x, 555);
            Assert.InRange(y, 40, 210);
        }
    }
}
