using Coglatas.Web.Controllers;
using Coglatas.Web.Models;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Coglatas.Tests.Aq;

public sealed class AqRosterImportControllerTests
{
    [Fact]
    public async Task PreviewRejectsAnAbsentFileBeforeReadingTheFormOrAccessingPersistence()
    {
        var controller = new AqRosterImportController(null!, new EphemeralDataProtectionProvider())
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };

        var response = Assert.IsType<ObjectResult>(await controller.Preview(Guid.NewGuid(), null, CancellationToken.None));

        Assert.Equal(StatusCodes.Status400BadRequest, response.StatusCode);
        Assert.Equal("ValidationFailed", Assert.IsType<ApiErrorEnvelope>(response.Value).Error.Code);
    }
}
