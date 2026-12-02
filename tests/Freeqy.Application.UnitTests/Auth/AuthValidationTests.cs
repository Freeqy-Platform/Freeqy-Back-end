using FluentValidation;
using Freeqy.Application;
using Freeqy.Application.Features.Auth;
using Microsoft.Extensions.DependencyInjection;

namespace Freeqy.Application.UnitTests.Auth;

public class AuthValidationTests
{
    private static readonly IServiceProvider Services = new ServiceCollection().AddApplication().BuildServiceProvider();

    private static FluentValidation.Results.ValidationResult Validate<T>(T message) =>
        Services.GetRequiredService<IValidator<T>>().Validate(message);

    [Theory]
    [InlineData("short1!A")]
    [InlineData("Valid#Pass1")]
    public void Register_accepts_strong_passwords(string password)
    {
        Validate(new RegisterCommand("a@b.com", "student_1", password, "Mona", "Ali")).IsValid.ShouldBeTrue();
    }

    [Theory]
    [InlineData("alllowercase1!")]
    [InlineData("NoDigits!!")]
    [InlineData("NoSymbol123")]
    [InlineData("S1!a")]
    public void Register_rejects_weak_passwords(string password)
    {
        var result = Validate(new RegisterCommand("a@b.com", "student_1", password, "Mona", "Ali"));

        result.IsValid.ShouldBeFalse();
        result.Errors.ShouldContain(e => e.PropertyName == nameof(RegisterCommand.Password));
    }

    [Theory]
    [InlineData("ab")]
    [InlineData("has space")]
    [InlineData("bad@name")]
    public void Register_rejects_invalid_usernames(string userName)
    {
        Validate(new RegisterCommand("a@b.com", userName, "Valid#Pass1", "Mona", "Ali"))
            .Errors.ShouldContain(e => e.PropertyName == nameof(RegisterCommand.UserName));
    }

    [Fact]
    public void Login_requires_both_fields()
    {
        var result = Validate(new LoginCommand("", ""));

        result.Errors.Select(e => e.PropertyName).Distinct()
            .ShouldBe([nameof(LoginCommand.EmailOrUserName), nameof(LoginCommand.Password)], ignoreOrder: true);
    }
}
