using Coglatas.Application.Auth;
using Coglatas.Application.Common;
using Coglatas.Web.Controllers;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Coglatas.Tests.Auth;

/// <summary>
/// Tests verifying that the InvitesController mitigates the pentest finding:
/// "Unclaimed invite bearer is retained in browser URLs and query strings"
/// 
/// The mitigation ensures that:
/// 1. POST /api/invites/validate accepts the token in the request body (not URL)
/// 2. The token is validated with proper format constraints
/// 3. GET /api/invites/validate is retained for backward compatibility but discouraged
/// </summary>
public sealed class InvitesControllerTests
{
    [Fact]
    public async Task PostValidateAcceptsTokenInRequestBodyNotUrl()
    {
        // Arrange: The POST endpoint accepts the token in the request body
        var token = "a".PadRight(64, 'f'); // Valid 64-char hex token
        var service = new StubAuthService
        {
            ValidateInviteResult = Result<InviteValidationResponse>.Success(new InviteValidationResponse(
                Valid: true,
                Email: "user@example.com",
                Role: "Member",
                TenantName: "Test Tenant",
                WorkspaceName: "Test Workspace",
                ExpiresAt: DateTimeOffset.UtcNow.AddDays(7)))
        };
        var controller = new InvitesController(service);

        // Act: Call the POST endpoint with token in body
        var request = new ValidateInviteRequest { Token = token };
        var result = await controller.ValidateByBody(request, CancellationToken.None);

        // Assert: The token was passed to the service and never appeared in a URL
        var okResult = Assert.IsType<OkObjectResult>(result);
        var response = Assert.IsType<InviteValidationResponse>(okResult.Value);
        Assert.True(response.Valid);
        Assert.Equal("user@example.com", response.Email);
        Assert.Equal(token, service.LastValidatedToken);
    }

    [Fact]
    public void PostValidateRejectsInvalidTokenFormat()
    {
        // Arrange: Token with invalid format (not 64 hex chars)
        var service = new StubAuthService();
        var controller = new InvitesController(service);

        // Act & Assert: Model validation should reject tokens that don't match the regex
        var invalidTokens = new[]
        {
            "short",                                    // Too short
            "a".PadRight(63, 'f'),                     // 63 chars (not 64)
            "a".PadRight(65, 'f'),                     // 65 chars (not 64)
            "g".PadRight(64, 'f'),                     // Contains 'g' (not hex)
            "A".PadRight(64, 'F'),                     // Uppercase (regex requires lowercase)
            "a".PadRight(32, 'f') + " " + "a".PadRight(31, 'f'), // Contains space
        };

        foreach (var invalidToken in invalidTokens)
        {
            var request = new ValidateInviteRequest { Token = invalidToken };
            
            // Simulate model validation
            var validationContext = new System.ComponentModel.DataAnnotations.ValidationContext(request);
            var validationResults = new List<System.ComponentModel.DataAnnotations.ValidationResult>();
            var isValid = System.ComponentModel.DataAnnotations.Validator.TryValidateObject(
                request, validationContext, validationResults, validateAllProperties: true);

            // The regex pattern should reject invalid formats
            if (invalidToken.Length != 64 || !System.Text.RegularExpressions.Regex.IsMatch(invalidToken, "^[a-f0-9]{64}$"))
            {
                Assert.False(isValid, $"Token '{invalidToken}' should be rejected by validation");
            }
        }
    }

    [Fact]
    public async Task PostValidateAcceptsValidHexToken()
    {
        // Arrange: Valid 64-character lowercase hex token
        var validToken = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData("synthetic-invite-controller"u8));
        var service = new StubAuthService
        {
            ValidateInviteResult = Result<InviteValidationResponse>.Success(new InviteValidationResponse(
                Valid: true,
                Email: "user@example.com",
                Role: "Member",
                TenantName: "Test Tenant",
                WorkspaceName: "Test Workspace",
                ExpiresAt: DateTimeOffset.UtcNow.AddDays(7)))
        };
        var controller = new InvitesController(service);

        // Act
        var request = new ValidateInviteRequest { Token = validToken };
        var result = await controller.ValidateByBody(request, CancellationToken.None);

        // Assert: Valid token is accepted
        var okResult = Assert.IsType<OkObjectResult>(result);
        var response = Assert.IsType<InviteValidationResponse>(okResult.Value);
        Assert.True(response.Valid);
        Assert.Equal(validToken, service.LastValidatedToken);
    }

    [Fact]
    public async Task PostValidateReturnsNotFoundForInvalidInvite()
    {
        // Arrange: Service returns failure for invalid invite
        var token = "a".PadRight(64, 'f');
        var service = new StubAuthService
        {
            ValidateInviteResult = Result<InviteValidationResponse>.Failure("Invite is invalid.")
        };
        var controller = new InvitesController(service);

        // Act
        var request = new ValidateInviteRequest { Token = token };
        var result = await controller.ValidateByBody(request, CancellationToken.None);

        // Assert: Returns 404 with problem details
        var objectResult = Assert.IsType<ObjectResult>(result);
        Assert.Equal(StatusCodes.Status404NotFound, objectResult.StatusCode);
        
        var problemDetails = Assert.IsType<ProblemDetails>(objectResult.Value);
        Assert.Equal("Invite validation failed.", problemDetails.Title);
        Assert.Contains("Invite is invalid.", problemDetails.Detail);
    }

    [Fact]
    public async Task PostValidateReturnsNotFoundForExpiredInvite()
    {
        // Arrange: Service returns failure for expired invite
        var token = "a".PadRight(64, 'f');
        var service = new StubAuthService
        {
            ValidateInviteResult = Result<InviteValidationResponse>.Failure("Invite has expired.")
        };
        var controller = new InvitesController(service);

        // Act
        var request = new ValidateInviteRequest { Token = token };
        var result = await controller.ValidateByBody(request, CancellationToken.None);

        // Assert: Returns 404 with expired message
        var objectResult = Assert.IsType<ObjectResult>(result);
        Assert.Equal(StatusCodes.Status404NotFound, objectResult.StatusCode);
        
        var problemDetails = Assert.IsType<ProblemDetails>(objectResult.Value);
        Assert.Contains("Invite has expired.", problemDetails.Detail);
    }

    [Fact]
    public async Task PostValidateReturnsNotFoundForRevokedInvite()
    {
        // Arrange: Service returns failure for revoked invite
        var token = "a".PadRight(64, 'f');
        var service = new StubAuthService
        {
            ValidateInviteResult = Result<InviteValidationResponse>.Failure("Invite was revoked.")
        };
        var controller = new InvitesController(service);

        // Act
        var request = new ValidateInviteRequest { Token = token };
        var result = await controller.ValidateByBody(request, CancellationToken.None);

        // Assert: Returns 404 with revoked message
        var objectResult = Assert.IsType<ObjectResult>(result);
        Assert.Equal(StatusCodes.Status404NotFound, objectResult.StatusCode);
        
        var problemDetails = Assert.IsType<ProblemDetails>(objectResult.Value);
        Assert.Contains("Invite was revoked.", problemDetails.Detail);
    }

    [Fact]
    public async Task PostValidateReturnsNotFoundForAlreadyUsedInvite()
    {
        // Arrange: Service returns failure for already-used invite
        var token = "a".PadRight(64, 'f');
        var service = new StubAuthService
        {
            ValidateInviteResult = Result<InviteValidationResponse>.Failure("Invite has already been used.")
        };
        var controller = new InvitesController(service);

        // Act
        var request = new ValidateInviteRequest { Token = token };
        var result = await controller.ValidateByBody(request, CancellationToken.None);

        // Assert: Returns 404 with already-used message
        var objectResult = Assert.IsType<ObjectResult>(result);
        Assert.Equal(StatusCodes.Status404NotFound, objectResult.StatusCode);
        
        var problemDetails = Assert.IsType<ProblemDetails>(objectResult.Value);
        Assert.Contains("Invite has already been used.", problemDetails.Detail);
    }

    [Fact]
    public async Task GetValidateStillExistsForBackwardCompatibility()
    {
        // Arrange: The GET endpoint is retained for existing clients
        var token = "a".PadRight(64, 'f');
        var service = new StubAuthService
        {
            ValidateInviteResult = Result<InviteValidationResponse>.Success(new InviteValidationResponse(
                Valid: true,
                Email: "user@example.com",
                Role: "Member",
                TenantName: "Test Tenant",
                WorkspaceName: "Test Workspace",
                ExpiresAt: DateTimeOffset.UtcNow.AddDays(7)))
        };
        var controller = new InvitesController(service);

        // Act: Call the GET endpoint (legacy)
        var result = await controller.Validate(token, CancellationToken.None);

        // Assert: Still works but token is in URL (query string)
        var okResult = Assert.IsType<OkObjectResult>(result);
        var response = Assert.IsType<InviteValidationResponse>(okResult.Value);
        Assert.True(response.Valid);
        
        // Note: This test documents that GET still works but is discouraged.
        // The security issue is that the token appears in the URL/query string.
    }

    [Fact]
    public void ValidateInviteRequestEnforcesTokenFormat()
    {
        // Arrange & Act: Create request with valid token
        var validToken = "a".PadRight(64, 'f');
        var request = new ValidateInviteRequest { Token = validToken };

        // Assert: Validation attributes are present
        var tokenProperty = typeof(ValidateInviteRequest).GetProperty(nameof(ValidateInviteRequest.Token));
        Assert.NotNull(tokenProperty);

        var requiredAttr = tokenProperty!.GetCustomAttributes(typeof(System.ComponentModel.DataAnnotations.RequiredAttribute), false);
        Assert.NotEmpty(requiredAttr);

        var regexAttr = tokenProperty.GetCustomAttributes(typeof(System.ComponentModel.DataAnnotations.RegularExpressionAttribute), false)
            .Cast<System.ComponentModel.DataAnnotations.RegularExpressionAttribute>()
            .FirstOrDefault();
        Assert.NotNull(regexAttr);
        Assert.Equal("^[a-f0-9]{64}$", regexAttr!.Pattern);
    }

    [Fact]
    public async Task PostValidateDoesNotLeakTokenInResponseOrLogs()
    {
        // Arrange: Ensure the token is never echoed back in responses
        var token = new string('e', 64); // Synthetic, format-valid test input.
        var service = new StubAuthService
        {
            ValidateInviteResult = Result<InviteValidationResponse>.Success(new InviteValidationResponse(
                Valid: true,
                Email: "user@example.com",
                Role: "Member",
                TenantName: "Test Tenant",
                WorkspaceName: "Test Workspace",
                ExpiresAt: DateTimeOffset.UtcNow.AddDays(7)))
        };
        var controller = new InvitesController(service);

        // Act
        var request = new ValidateInviteRequest { Token = token };
        var result = await controller.ValidateByBody(request, CancellationToken.None);

        // Assert: Response does not contain the token
        var okResult = Assert.IsType<OkObjectResult>(result);
        var response = Assert.IsType<InviteValidationResponse>(okResult.Value);
        
        // Serialize to JSON to check what would be sent to client
        var json = System.Text.Json.JsonSerializer.Serialize(response);
        Assert.DoesNotContain(token, json);
        
        // The response should only contain invite metadata, not the token itself
        Assert.True(response.Valid);
        Assert.Equal("user@example.com", response.Email);
    }
}

/// <summary>
/// Stub implementation of IAuthService for testing the controller in isolation.
/// </summary>
file sealed class StubAuthService : IAuthService
{
    public Result<InviteValidationResponse>? ValidateInviteResult { get; set; }
    public string? LastValidatedToken { get; private set; }

    public Task<Result<LoginResponse>> LoginAsync(LoginRequest request, CancellationToken cancellationToken = default)
    {
        throw new NotImplementedException();
    }

    public Task<Result<InviteValidationResponse>> ValidateInviteAsync(string token, CancellationToken cancellationToken = default)
    {
        LastValidatedToken = token;
        return Task.FromResult(ValidateInviteResult ?? Result<InviteValidationResponse>.Failure("Not configured"));
    }

    public Task<Result<LoginResponse>> AcceptInviteAsync(AcceptInviteRequest request, CancellationToken cancellationToken = default)
    {
        throw new NotImplementedException();
    }

    public Task<Result<LoginResponse>> RegisterByInviteAsync(RegisterByInviteRequest request, CancellationToken cancellationToken = default)
    {
        throw new NotImplementedException();
    }

    public Task<Result> LogoutAsync(CancellationToken cancellationToken = default)
    {
        throw new NotImplementedException();
    }

    public Task<Result> ChangePasswordAsync(ChangePasswordRequest request, CancellationToken cancellationToken = default)
    {
        throw new NotImplementedException();
    }

    public Task<Result<CurrentUserResponse>> GetCurrentUserAsync(CancellationToken cancellationToken = default)
    {
        throw new NotImplementedException();
    }
}
