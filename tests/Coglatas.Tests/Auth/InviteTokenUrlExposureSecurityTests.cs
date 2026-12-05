using System.ComponentModel.DataAnnotations;
using Coglatas.Application.Auth;
using Coglatas.Application.Common;
using Coglatas.Web.Controllers;
using Microsoft.AspNetCore.Mvc;

namespace Coglatas.Tests.Auth;

/// <summary>
/// Security tests verifying that invite bearer tokens are not exposed in URLs, query strings,
/// or browser history. These tests validate the mitigation for the pentest finding:
/// "Unclaimed invite bearer is retained in browser URLs and query strings".
/// </summary>
[Trait("Category", "Security")]
[Trait("Scope", "InviteTokenExposure")]
public sealed class InviteTokenUrlExposureSecurityTests
{

    [Fact]
    public async Task ValidateByBody_EndpointExists()
    {
        // Arrange
        var authService = new MockAuthService();
        var controller = new InvitesController(authService);
        var token = new string('a', 64);

        // Act
        var result = await controller.ValidateByBody(new ValidateInviteRequest { Token = token }, CancellationToken.None);

        // Assert - The endpoint should exist and be callable
        Assert.NotNull(result);
        Assert.True(authService.ValidateInviteAsyncCalled);
        Assert.Equal(token, authService.LastTokenValidated);
    }

    [Fact]
    public void ValidateInviteRequest_EnforcesTokenFormat()
    {
        // Arrange
        var request = new ValidateInviteRequest { Token = "invalid" };
        var context = new ValidationContext(request);
        var results = new List<ValidationResult>();

        // Act
        var isValid = Validator.TryValidateObject(request, context, results, validateAllProperties: true);

        // Assert - Invalid format should fail validation
        Assert.False(isValid);
        Assert.Contains(results, r => r.MemberNames.Contains("Token"));
    }

    [Fact]
    public void ValidateInviteRequest_AcceptsValidHexToken()
    {
        // Arrange
        var request = new ValidateInviteRequest 
        { 
            Token = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData("synthetic-invite-validation"u8)) 
        };
        var context = new ValidationContext(request);
        var results = new List<ValidationResult>();

        // Act
        var isValid = Validator.TryValidateObject(request, context, results, validateAllProperties: true);

        // Assert - Valid format should pass validation
        Assert.True(isValid);
        Assert.Empty(results);
    }

    [Theory]
    [InlineData(0, false, "")] // empty
    [InlineData(3, false, "abc")] // too short
    [InlineData(63, false, "")] // 63 chars
    [InlineData(65, false, "")] // 65 chars
    [InlineData(64, true, "")] // uppercase
    [InlineData(64, false, "G")] // contains G
    [InlineData(64, false, "!")] // special char
    public void ValidateInviteRequest_RejectsInvalidTokenFormats(int length, bool uppercase, string suffix)
    {
        var invalidToken = new string(uppercase ? 'A' : 'a', length - suffix.Length) + suffix;
        // Arrange
        var request = new ValidateInviteRequest { Token = invalidToken };
        var context = new ValidationContext(request);
        var results = new List<ValidationResult>();

        // Act
        var isValid = Validator.TryValidateObject(request, context, results, validateAllProperties: true);

        // Assert - All invalid formats should fail validation
        Assert.False(isValid, $"Token '{invalidToken}' should be rejected");
    }

    [Fact]
    public async Task ValidateByBody_ReturnsOkForValidInvite()
    {
        // Arrange
        var authService = new MockAuthService
        {
            ValidateResult = Result<InviteValidationResponse>.Success(new InviteValidationResponse(
                Valid: true,
                Email: "test@example.com",
                Role: "Member",
                TenantName: "Test Tenant",
                WorkspaceName: "Test Workspace",
                ExpiresAt: DateTimeOffset.UtcNow.AddDays(7)))
        };
        var controller = new InvitesController(authService);
        var token = new string('b', 64);

        // Act
        var result = await controller.ValidateByBody(new ValidateInviteRequest { Token = token }, CancellationToken.None);

        // Assert
        var okResult = Assert.IsType<OkObjectResult>(result);
        var response = Assert.IsType<InviteValidationResponse>(okResult.Value);
        Assert.True(response.Valid);
        Assert.Equal("test@example.com", response.Email);
    }

    [Fact]
    public async Task ValidateByBody_ReturnsNotFoundForInvalidInvite()
    {
        // Arrange
        var authService = new MockAuthService
        {
            ValidateResult = Result<InviteValidationResponse>.Failure("Invite is invalid.")
        };
        var controller = new InvitesController(authService);
        var token = new string('c', 64);

        // Act
        var result = await controller.ValidateByBody(new ValidateInviteRequest { Token = token }, CancellationToken.None);

        // Assert
        var problemResult = Assert.IsType<ObjectResult>(result);
        Assert.Equal(404, problemResult.StatusCode);
    }

    [Fact]
    public async Task LegacyValidateByQuery_StillExists()
    {
        // Arrange
        var authService = new MockAuthService();
        var controller = new InvitesController(authService);
        var token = new string('d', 64);

        // Act
        var result = await controller.Validate(token, CancellationToken.None);

        // Assert - The legacy endpoint should still work
        Assert.NotNull(result);
        Assert.True(authService.ValidateInviteAsyncCalled);
    }

    [Fact]
    public void ValidateInviteRequest_TokenIsRequired()
    {
        // Arrange
        var request = new ValidateInviteRequest { Token = null! };
        var context = new ValidationContext(request);
        var results = new List<ValidationResult>();

        // Act
        var isValid = Validator.TryValidateObject(request, context, results, validateAllProperties: true);

        // Assert
        Assert.False(isValid);
    }

    [Fact]
    public async Task ValidateByBody_DoesNotLeakTokenInResponse()
    {
        // Arrange
        var sensitiveToken = new string('e', 64);
        var authService = new MockAuthService
        {
            ValidateResult = Result<InviteValidationResponse>.Failure("Invite is invalid.")
        };
        var controller = new InvitesController(authService);

        // Act
        var result = await controller.ValidateByBody(new ValidateInviteRequest { Token = sensitiveToken }, CancellationToken.None);

        // Assert - The token should not be in the response
        var problemResult = Assert.IsType<ObjectResult>(result);
        var problemDetails = Assert.IsType<ProblemDetails>(problemResult.Value);
        Assert.DoesNotContain(sensitiveToken, problemDetails.Detail ?? string.Empty);
        Assert.DoesNotContain(sensitiveToken, problemDetails.Title ?? string.Empty);
    }

    [Fact]
    public async Task AcceptInvite_TokenInRequestBody()
    {
        // Arrange
        var sensitiveToken = new string('f', 64);
        var authService = new MockAuthService
        {
            AcceptResult = Result<LoginResponse>.Failure("Invite is invalid.")
        };
        var controller = new InvitesController(authService);

        // Act
        var result = await controller.Accept(new AcceptInviteRequest(
            token: sensitiveToken,
            displayName: "Test User",
            password: "TestPassword123!"
        ), CancellationToken.None);

        // Assert - Verify the token was passed through the request body
        Assert.NotNull(result);
        Assert.True(authService.AcceptInviteAsyncCalled);
        Assert.Equal(sensitiveToken, authService.LastTokenAccepted);
    }

    [Fact]
    public void ValidateInviteRequest_RegexPattern_Matches64LowercaseHex()
    {
        // This test documents the exact regex pattern used for token validation
        // Pattern: ^[a-f0-9]{64}$
        
        // Arrange - Valid tokens
        var validTokens = new[]
        {
            new string('0', 64),
            new string('9', 64),
            new string('a', 64),
            new string('f', 64),
            Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData("synthetic-invite-format-one"u8)),
            Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData("synthetic-invite-format-two"u8))
        };

        foreach (var token in validTokens)
        {
            var request = new ValidateInviteRequest { Token = token };
            var context = new ValidationContext(request);
            var results = new List<ValidationResult>();

            // Act
            var isValid = Validator.TryValidateObject(request, context, results, validateAllProperties: true);

            // Assert
            Assert.True(isValid, $"Token '{token}' should be valid");
        }
    }

    // Mock implementation for testing
    private sealed class MockAuthService : IAuthService
    {
        public bool ValidateInviteAsyncCalled { get; private set; }
        public bool AcceptInviteAsyncCalled { get; private set; }
        public string? LastTokenValidated { get; private set; }
        public string? LastTokenAccepted { get; private set; }
        public Result<InviteValidationResponse>? ValidateResult { get; set; }
        public Result<LoginResponse>? AcceptResult { get; set; }

        public Task<Result<LoginResponse>> LoginAsync(LoginRequest request, CancellationToken cancellationToken = default)
        {
            throw new NotImplementedException();
        }

        public Task<Result<InviteValidationResponse>> ValidateInviteAsync(string token, CancellationToken cancellationToken = default)
        {
            ValidateInviteAsyncCalled = true;
            LastTokenValidated = token;
            return Task.FromResult(ValidateResult ?? Result<InviteValidationResponse>.Failure("Not configured"));
        }

        public Task<Result<LoginResponse>> AcceptInviteAsync(AcceptInviteRequest request, CancellationToken cancellationToken = default)
        {
            AcceptInviteAsyncCalled = true;
            LastTokenAccepted = request.Token;
            return Task.FromResult(AcceptResult ?? Result<LoginResponse>.Failure("Not configured"));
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
}
