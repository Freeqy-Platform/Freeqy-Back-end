using Freeqy.Domain.Legal;

namespace Freeqy.Application.UnitTests.Legal;

public class LegalDocumentTests
{
    private static readonly DateTime Now = new(2026, 12, 21, 10, 0, 0, DateTimeKind.Utc);
    private readonly Guid _admin = Guid.NewGuid();

    [Fact]
    public void Publish_sets_every_field_and_trims_text()
    {
        var result = LegalDocument.Publish(
            LegalDocumentType.Terms, 2, "  Terms of use  ", "  # Terms\nBe nice.  ", "  https://freeqy.test/terms  ", "  Added a section  ", _admin, Now);

        result.IsSuccess.ShouldBeTrue();
        var doc = result.Value;
        doc.Id.ShouldNotBe(Guid.Empty);
        doc.Type.ShouldBe(LegalDocumentType.Terms);
        doc.Version.ShouldBe(2);
        doc.Title.ShouldBe("Terms of use");
        doc.Content.ShouldBe("# Terms\nBe nice.");
        doc.Url.ShouldBe("https://freeqy.test/terms");
        doc.ChangeSummary.ShouldBe("Added a section");
        doc.PublishedAt.ShouldBe(Now);
        doc.PublishedById.ShouldBe(_admin);
    }

    [Fact]
    public void Publish_accepts_content_alone()
    {
        var doc = LegalDocument.Publish(LegalDocumentType.Privacy, 1, "Privacy", "We keep little.", null, null, _admin, Now).Value;

        doc.Content.ShouldBe("We keep little.");
        doc.Url.ShouldBeNull();
        doc.ChangeSummary.ShouldBeNull();
    }

    [Fact]
    public void Publish_accepts_a_url_alone_and_clears_blank_content()
    {
        var doc = LegalDocument.Publish(LegalDocumentType.Privacy, 1, "Privacy", "   ", "https://freeqy.test/privacy", " ", _admin, Now).Value;

        doc.Content.ShouldBeNull();
        doc.Url.ShouldBe("https://freeqy.test/privacy");
        doc.ChangeSummary.ShouldBeNull();
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("", "")]
    [InlineData("   ", "\t")]
    public void Publish_without_content_or_url_fails(string? content, string? url)
    {
        var result = LegalDocument.Publish(LegalDocumentType.Terms, 1, "Terms", content, url, null, _admin, Now);

        result.IsFailure.ShouldBeTrue();
        result.Error.ShouldBe(LegalErrors.ContentRequired);
    }

    [Fact]
    public void Acceptance_records_the_user_the_version_and_the_ip()
    {
        var doc = LegalDocument.Publish(LegalDocumentType.Terms, 3, "Terms", "Text", null, null, _admin, Now).Value;
        var user = Guid.NewGuid();
        var acceptedAt = Now.AddHours(1);

        var acceptance = LegalAcceptance.Create(user, doc, "203.0.113.7", acceptedAt);

        acceptance.Id.ShouldNotBe(Guid.Empty);
        acceptance.UserId.ShouldBe(user);
        acceptance.DocumentId.ShouldBe(doc.Id);
        acceptance.Type.ShouldBe(LegalDocumentType.Terms);
        acceptance.Version.ShouldBe(3);
        acceptance.AcceptedAt.ShouldBe(acceptedAt);
        acceptance.IpAddress.ShouldBe("203.0.113.7");
    }

    [Fact]
    public void Acceptance_allows_a_missing_ip_and_cuts_one_that_is_too_long()
    {
        var doc = LegalDocument.Publish(LegalDocumentType.Privacy, 1, "Privacy", "Text", null, null, _admin, Now).Value;

        LegalAcceptance.Create(Guid.NewGuid(), doc, null, Now).IpAddress.ShouldBeNull();

        var longIp = new string('a', LegalAcceptance.IpAddressMaxLength + 10);
        LegalAcceptance.Create(Guid.NewGuid(), doc, longIp, Now).IpAddress!.Length.ShouldBe(LegalAcceptance.IpAddressMaxLength);
    }
}
