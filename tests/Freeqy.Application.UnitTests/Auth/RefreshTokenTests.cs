using Freeqy.Application.Features.Auth;
using Freeqy.Domain.Users;

namespace Freeqy.Application.UnitTests.Auth;

public class RefreshTokenTests
{
    private static readonly DateTime Now = new(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Hash_is_deterministic_and_never_the_raw_token()
    {
        var raw = RefreshTokenHasher.Generate();

        RefreshTokenHasher.Hash(raw).ShouldBe(RefreshTokenHasher.Hash(raw));
        RefreshTokenHasher.Hash(raw).ShouldNotBe(raw);
        RefreshTokenHasher.Generate().ShouldNotBe(raw);
    }

    [Fact]
    public void New_token_is_active_until_it_expires()
    {
        var user = User.Create("a@b.com", "mona", "Mona", "Ali");
        var token = user.AddRefreshToken("hash", Now.AddDays(1), Now);

        token.IsActive(Now).ShouldBeTrue();
        token.IsActive(Now.AddDays(1)).ShouldBeFalse();
    }

    [Fact]
    public void Revoke_records_the_replacement_and_only_happens_once()
    {
        var user = User.Create("a@b.com", "mona", "Mona", "Ali");
        var token = user.AddRefreshToken("hash", Now.AddDays(1), Now);

        token.Revoke(Now, "next");
        token.Revoke(Now.AddHours(1), "other");

        token.IsRevoked.ShouldBeTrue();
        token.RevokedAt.ShouldBe(Now);
        token.ReplacedByTokenHash.ShouldBe("next");
    }

    [Fact]
    public void Blocking_a_user_revokes_all_active_tokens()
    {
        var user = User.Create("a@b.com", "mona", "Mona", "Ali");
        user.AddRefreshToken("a", Now.AddDays(1), Now);
        user.AddRefreshToken("b", Now.AddDays(1), Now);

        user.Block("spam", Now);

        user.IsBlocked.ShouldBeTrue();
        user.RefreshTokens.ShouldAllBe(t => t.IsRevoked);
    }
}
