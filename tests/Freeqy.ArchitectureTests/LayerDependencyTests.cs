using System.Reflection;
using NetArchTest.Rules;

namespace Freeqy.ArchitectureTests;

/// <summary>
/// Enforces the Clean Architecture dependency rule: Domain ← Application ← Infrastructure ← Api.
/// </summary>
public class LayerDependencyTests
{
    private static readonly Assembly Domain = typeof(Freeqy.Domain.Common.Result).Assembly;
    private static readonly Assembly Application = typeof(Freeqy.Application.DependencyInjection).Assembly;
    private static readonly Assembly Infrastructure = typeof(Freeqy.Infrastructure.DependencyInjection).Assembly;

    private const string ApplicationNs = "Freeqy.Application";
    private const string InfrastructureNs = "Freeqy.Infrastructure";
    private const string ApiNs = "Freeqy.Api";

    [Fact]
    public void Domain_does_not_depend_on_other_layers_or_EF_Core()
    {
        var result = Types.InAssembly(Domain)
            .ShouldNot()
            .HaveDependencyOnAny(ApplicationNs, InfrastructureNs, ApiNs, "Microsoft.EntityFrameworkCore", "Microsoft.AspNetCore.Http")
            .GetResult();

        result.IsSuccessful.ShouldBeTrue(Failing(result));
    }

    [Fact]
    public void Application_does_not_depend_on_Infrastructure_or_Api()
    {
        var result = Types.InAssembly(Application)
            .ShouldNot()
            .HaveDependencyOnAny(InfrastructureNs, ApiNs, "Microsoft.AspNetCore.Http", "Microsoft.AspNetCore.Mvc")
            .GetResult();

        result.IsSuccessful.ShouldBeTrue(Failing(result));
    }

    [Fact]
    public void Infrastructure_does_not_depend_on_Api()
    {
        var result = Types.InAssembly(Infrastructure)
            .ShouldNot()
            .HaveDependencyOn(ApiNs)
            .GetResult();

        result.IsSuccessful.ShouldBeTrue(Failing(result));
    }

    [Fact]
    public void Handlers_are_sealed()
    {
        var result = Types.InAssembly(Application)
            .That().HaveNameEndingWith("Handler")
            .Should().BeSealed()
            .GetResult();

        result.IsSuccessful.ShouldBeTrue(Failing(result));
    }

    [Fact]
    public void Every_command_and_query_has_a_handler()
    {
        var messages = Application.GetTypes()
            .Where(t => t is { IsAbstract: false, IsInterface: false } &&
                        t.GetInterfaces().Any(i => i.Namespace == "Freeqy.Application.Abstractions.Messaging"))
            .Where(t => !t.Name.EndsWith("Handler"))
            .ToList();

        var handled = Application.GetTypes()
            .SelectMany(t => t.GetInterfaces())
            .Where(i => i.IsGenericType && i.Name.Contains("Handler"))
            .Select(i => i.GetGenericArguments()[0])
            .ToHashSet();

        messages.Where(m => !handled.Contains(m)).Select(m => m.Name).ShouldBeEmpty();
    }

    private static string Failing(TestResult result) =>
        "Violating types: " + string.Join(", ", result.FailingTypeNames ?? []);
}
