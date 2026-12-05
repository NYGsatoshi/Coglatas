using Coglatas.Web.Controllers;
using Coglatas.Web.Models;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Primitives;

namespace Coglatas.Tests.Aq;

public sealed class AqRosterImportControllerTests
{
    [Fact]
    public async Task PreviewRejectsAnAbsentFileBeforeReadingTheFormOrAccessingPersistence()
    {
        var controller = CreateController();

        var response = Assert.IsType<ObjectResult>(await controller.Preview(Guid.NewGuid(), null, CancellationToken.None));

        Assert.Equal(StatusCodes.Status400BadRequest, response.StatusCode);
        Assert.Equal("ValidationFailed", Assert.IsType<ApiErrorEnvelope>(response.Value).Error.Code);
    }

    [Theory]
    [InlineData(null, false, "The roster CSV header is invalid.")]
    [InlineData("file", false, "Provide one bounded CSV file.")]
    [InlineData("additionalFile", false, "Provide one bounded CSV file.")]
    [InlineData(null, true, "Provide one bounded CSV file.")]
    public async Task PreviewRequiresExactlyOnePartBeforeReadingTheCsv(
        string? additionalFileName, bool includeField, string expectedMessage)
    {
        var controller = CreateController();
        using var stream = new MemoryStream("ordinary text"u8.ToArray());
        var file = new FormFile(stream, 0, stream.Length, "file", "roster.csv");
        var files = new FormFileCollection { file };
        if (additionalFileName is not null)
            files.Add(new FormFile(stream, 0, stream.Length, additionalFileName, "additional.csv"));
        var fields = new Dictionary<string, StringValues>();
        if (includeField)
            fields.Add("note", "ordinary text");
        controller.Request.Form = new FormCollection(fields, files);

        var response = Assert.IsType<ObjectResult>(await controller.Preview(Guid.NewGuid(), file, CancellationToken.None));

        Assert.Equal(StatusCodes.Status400BadRequest, response.StatusCode);
        var error = Assert.IsType<ApiErrorEnvelope>(response.Value).Error;
        Assert.Equal("ValidationFailed", error.Code);
        Assert.Equal(expectedMessage, error.Message);
    }

    private static AqRosterImportController CreateController() =>
        new(null!, new EphemeralDataProtectionProvider())
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
}
