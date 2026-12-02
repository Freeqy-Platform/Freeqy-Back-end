using FluentValidation;
using Freeqy.Application.Abstractions.Storage;
using Freeqy.Application.Features.Catalog;
using Freeqy.Application.Features.Users;
using Freeqy.Domain.Users;
using Microsoft.Extensions.DependencyInjection;

namespace Freeqy.Application.UnitTests.Users;

public class ProfileValidationTests
{
    private static readonly IServiceProvider Services = new ServiceCollection()
        .AddSingleton(TimeProvider.System)
        .AddApplication()
        .BuildServiceProvider();

    private static FluentValidation.Results.ValidationResult Validate<T>(T message) =>
        Services.GetRequiredService<IValidator<T>>().Validate(message);

    private static UpdateProfileCommand Profile(string? phone = null, int? graduationYear = null) =>
        new("Mona", "Ali", null, UserAvailability.Available, null, true, "Cairo University", null, graduationYear, phone);

    [Theory]
    [InlineData("+20 100 123 4567")]
    [InlineData("01001234567")]
    [InlineData(null)]
    public void Profile_accepts_valid_or_empty_phone(string? phone) =>
        Validate(Profile(phone)).IsValid.ShouldBeTrue();

    [Theory]
    [InlineData("call me")]
    [InlineData("123")]
    public void Profile_rejects_invalid_phone(string phone) =>
        Validate(Profile(phone)).Errors.ShouldContain(e => e.PropertyName == nameof(UpdateProfileCommand.PhoneNumber));

    [Fact]
    public void Profile_rejects_unrealistic_graduation_year() =>
        Validate(Profile(graduationYear: 1800)).IsValid.ShouldBeFalse();

    [Theory]
    [InlineData("javascript:alert(1)")]
    [InlineData("data:text/html;base64,AAAA")]
    [InlineData("github.com/user")]
    public void Social_links_must_be_http_urls(string url)
    {
        var command = new ReplaceMySocialLinksCommand([new SocialLinkRequest(SocialPlatform.GitHub, url)]);

        Validate(command).IsValid.ShouldBeFalse();
    }

    [Fact]
    public void Social_links_allow_one_per_platform()
    {
        var command = new ReplaceMySocialLinksCommand(
        [
            new SocialLinkRequest(SocialPlatform.GitHub, "https://github.com/a"),
            new SocialLinkRequest(SocialPlatform.GitHub, "https://github.com/b")
        ]);

        Validate(command).IsValid.ShouldBeFalse();
    }

    [Fact]
    public void Education_end_date_cannot_precede_start_date()
    {
        var command = new ReplaceMyEducationCommand(
            [new EducationRequest("Cairo University", null, null, new DateOnly(2024, 9, 1), new DateOnly(2023, 6, 1), null, null)]);

        Validate(command).IsValid.ShouldBeFalse();
    }

    [Fact]
    public void Skills_are_capped()
    {
        var command = new SetMySkillsCommand(Enumerable.Range(0, User.MaxSkills + 1).Select(_ => Guid.NewGuid()).ToList());

        Validate(command).IsValid.ShouldBeFalse();
    }

    [Fact]
    public void Image_upload_rejects_wrong_type_and_oversized_files()
    {
        var gif = new UploadProfileImageCommand(ProfileImageKind.Photo, new FileUpload(Stream.Null, "a.gif", "image/gif", 100));
        var huge = new UploadProfileImageCommand(ProfileImageKind.Photo, new FileUpload(Stream.Null, "a.png", "image/png", ImageFiles.MaxBytes + 1));

        Validate(gif).IsValid.ShouldBeFalse();
        Validate(huge).IsValid.ShouldBeFalse();
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Catalog_names_cannot_be_blank(string name) =>
        Validate(new CreateCatalogItemCommand(CatalogKind.Skills, name)).IsValid.ShouldBeFalse();

    [Fact]
    public void Catalog_names_are_limited_after_cleaning() =>
        Validate(new CreateCatalogItemCommand(CatalogKind.Skills, new string('a', 101))).IsValid.ShouldBeFalse();
}
