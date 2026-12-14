using FluentValidation;
using Freeqy.Application.Features.Auth;
using Freeqy.Application.Features.Kanban;
using Freeqy.Application.Features.Meetings;
using Freeqy.Application.Features.Notifications;
using Microsoft.Extensions.DependencyInjection;

namespace Freeqy.Application;

public static class DependencyInjection
{
    /// <summary>
    /// Registers validators and application services. Mediator itself is registered by the host,
    /// because its source generator must run in the host project.
    /// </summary>
    public static IServiceCollection AddApplication(this IServiceCollection services)
    {
        services.AddValidatorsFromAssembly(typeof(DependencyInjection).Assembly, includeInternalTypes: true);

        services.AddOptions<RefreshTokenOptions>().BindConfiguration(RefreshTokenOptions.SectionName);
        services.AddScoped<AuthTokenIssuer>();

        services.AddOptions<NotificationOptions>().BindConfiguration(NotificationOptions.SectionName);
        services.AddScoped<NotificationDispatcher>();

        services.AddOptions<MeetingOptions>().BindConfiguration(MeetingOptions.SectionName);
        services.AddOptions<TaskOptions>().BindConfiguration(TaskOptions.SectionName);

        return services;
    }
}
