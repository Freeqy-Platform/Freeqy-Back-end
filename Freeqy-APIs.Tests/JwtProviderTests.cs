using Freeqy_APIs.Authentication;
using Freeqy_APIs.Entities;
using Microsoft.Extensions.Options;

namespace Freeqy_APIs.Tests;

public class JwtProviderTests
{
    private static JwtProvider Create(string key = "unit-test-key-unit-test-key-unit-test-key-12345") =>
        new(Options.Create(new JwtOptions
        {
            Key = key, Issuer = "FreeqyApp", Audience = "Freeqy users", ExpiryMinutes = 30
        }));

    private static ApplicationUser User() => new()
    {
        Id = "user-1", Email = "a@b.com", FirstName = "A", LastName = "B", UserName = "ab"
    };

    [Fact]
    public void GenerateToken_ThenValidate_ReturnsUserId()
    {
        var provider = Create();
        var (token, expiresIn) = provider.GenerateToken(User());

        Assert.Equal(30, expiresIn);
        Assert.Equal("user-1", provider.ValidateToken(token));
    }

    [Fact]
    public void ValidateToken_WithDifferentKey_ReturnsNull()
    {
        var (token, _) = Create().GenerateToken(User());
        var other = Create("another-key-another-key-another-key-another-1");

        Assert.Null(other.ValidateToken(token));
    }

    [Fact]
    public void ValidateToken_Garbage_ReturnsNull() =>
        Assert.Null(Create().ValidateToken("not-a-token"));
}
