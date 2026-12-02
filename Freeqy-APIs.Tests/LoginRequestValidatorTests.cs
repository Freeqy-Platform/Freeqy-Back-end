using Freeqy_APIs.Contracts.Authentication;

namespace Freeqy_APIs.Tests;

public class LoginRequestValidatorTests
{
    private readonly LoginRequestValidator _validator = new();

    [Fact]
    public void ValidRequest_Passes() =>
        Assert.True(_validator.Validate(new LoginRequest("user@x.com", "pw")).IsValid);

    [Theory]
    [InlineData("", "pw")]
    [InlineData("ab", "pw")]
    [InlineData("user@x.com", "")]
    public void InvalidRequest_Fails(string login, string password) =>
        Assert.False(_validator.Validate(new LoginRequest(login, password)).IsValid);
}
