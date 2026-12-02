using Freeqy.Api.Infrastructure;
using Freeqy.Application.Abstractions.Data;
using Freeqy.Application.Features.Notifications;
using Mediator;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Freeqy.Api.Controllers;

/// <summary>
/// The caller's in-app notifications and notification preferences. Someone else's notification is 404.
/// Realtime events come from the SignalR hub at /hubs/notifications.
/// </summary>
[Route("api/v1/notifications")]
[Authorize]
public sealed class NotificationsController(ISender sender) : ApiController
{
    /// <summary>Latest first. <c>unreadOnly=true</c> for unread ones.</summary>
    [HttpGet]
    [ProducesResponseType<PagedResponse<NotificationResponse>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> List([FromQuery] ListNotificationsQuery query, CancellationToken cancellationToken) =>
        Match(await sender.Send(query, cancellationToken), Ok);

    [HttpGet("unread-count")]
    [ProducesResponseType<UnreadCountResponse>(StatusCodes.Status200OK)]
    public async Task<IActionResult> UnreadCount(CancellationToken cancellationToken) =>
        Match(await sender.Send(new GetUnreadNotificationCountQuery(), cancellationToken), Ok);

    [HttpPost("{notificationId:guid}/read")]
    public async Task<IActionResult> MarkRead(Guid notificationId, CancellationToken cancellationToken) =>
        Match(await sender.Send(new MarkNotificationReadCommand(notificationId), cancellationToken), NoContent);

    [HttpPost("read-all")]
    public async Task<IActionResult> MarkAllRead(CancellationToken cancellationToken) =>
        Match(await sender.Send(new MarkAllNotificationsReadCommand(), cancellationToken), NoContent);

    [HttpDelete("{notificationId:guid}")]
    public async Task<IActionResult> Delete(Guid notificationId, CancellationToken cancellationToken) =>
        Match(await sender.Send(new DeleteNotificationCommand(notificationId), cancellationToken), NoContent);

    /// <summary>Deletes the caller's read notifications, or all of them with <c>all=true</c>.</summary>
    [HttpDelete]
    public async Task<IActionResult> DeleteMany([FromQuery] bool all, CancellationToken cancellationToken) =>
        Match(await sender.Send(new DeleteNotificationsCommand(all), cancellationToken), NoContent);

    // ---------- Preferences ----------

    /// <summary>Every notification type and whether the caller gets it (on unless turned off).</summary>
    [HttpGet("preferences")]
    [ProducesResponseType<IReadOnlyList<NotificationPreferenceResponse>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Preferences(CancellationToken cancellationToken) =>
        Match(await sender.Send(new GetNotificationPreferencesQuery(), cancellationToken), Ok);

    /// <summary>Turns the listed types on or off. Invitations can't be turned off (403).</summary>
    [HttpPut("preferences")]
    [ProducesResponseType<IReadOnlyList<NotificationPreferenceResponse>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> UpdatePreferences(PreferencesRequest request, CancellationToken cancellationToken) =>
        Match(await sender.Send(new UpdateNotificationPreferencesCommand(request.Preferences), cancellationToken), Ok);

    public sealed record PreferencesRequest(IReadOnlyList<NotificationPreferenceChange> Preferences);
}
