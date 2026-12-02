using System.Net;
using System.Text.Json.Serialization;
using Freeqy.Api.IntegrationTests.Infrastructure;
using Freeqy.Api.IntegrationTests.Messaging;
using Freeqy.Application.Features.Notifications;
using Freeqy.Domain.Notifications;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;

namespace Freeqy.Api.IntegrationTests.Notifications;

[Collection(ApiCollection.Name)]
public sealed class NotificationsHubTests(FreeqyApiFactory factory)
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private HubConnection Connect(string? accessToken) =>
        new HubConnectionBuilder()
            .WithUrl(new Uri(factory.Server.BaseAddress, "hubs/notifications"), options =>
            {
                // TestServer has no real sockets; long polling goes through its in-memory handler
                options.Transports = HttpTransportType.LongPolling;
                options.HttpMessageHandlerFactory = _ => factory.Server.CreateHandler();
                options.AccessTokenProvider = () => Task.FromResult(accessToken);
            })
            .AddJsonProtocol(o => o.PayloadSerializerOptions.Converters.Add(new JsonStringEnumConverter()))
            .Build();

    private async Task<HubConnection> ConnectAsync(TestAccount user)
    {
        var connection = Connect(user.Client.DefaultRequestHeaders.Authorization!.Parameter);
        await connection.StartAsync();
        return connection;
    }

    [Fact]
    public async Task New_notifications_are_pushed_to_the_recipient_only()
    {
        var owner = await factory.CreateUserAsync();
        var mona = await factory.CreateUserAsync();
        var bystander = await factory.CreateUserAsync();
        var teamId = await MessagingScenario.CreateTeam(owner);

        await using var monaHub = await ConnectAsync(mona);
        await using var bystanderHub = await ConnectAsync(bystander);

        var received = new TaskCompletionSource<NotificationResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        var counts = new List<int>();
        var leaked = 0;
        monaHub.On<NotificationResponse>("NotificationReceived", n => received.TrySetResult(n));
        monaHub.On<int>("UnreadCountChanged", c => { lock (counts) counts.Add(c); });
        bystanderHub.On<NotificationResponse>("NotificationReceived", _ => Interlocked.Increment(ref leaked));

        var invitationId = await NotificationsScenario.InviteToTeam(owner, teamId, mona);

        var notification = await received.Task.WaitAsync(Timeout);
        notification.Type.ShouldBe(NotificationType.TeamInvitationReceived);
        notification.InvitationId.ShouldBe(invitationId);
        notification.Actor!.UserId.ShouldBe(owner.Id);

        // Reading pushes the new count too
        (await mona.Client.PostAsync($"/api/v1/notifications/{notification.Id}/read", null)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        await WaitUntil(() => { lock (counts) return counts.Count >= 2; });

        lock (counts)
            counts.ShouldBe([1, 0]);
        leaked.ShouldBe(0);
    }

    [Fact]
    public async Task Message_notifications_are_pushed_again_when_they_change()
    {
        var ali = await factory.CreateUserAsync();
        var mona = await factory.CreateUserAsync();
        var conversationId = await MessagingScenario.StartDm(ali, mona);

        await using var monaHub = await ConnectAsync(mona);
        var pushed = new List<NotificationResponse>();
        monaHub.On<NotificationResponse>("NotificationReceived", n => { lock (pushed) pushed.Add(n); });

        await MessagingScenario.Post(ali, conversationId, "one");
        await MessagingScenario.Post(ali, conversationId, "two");
        await WaitUntil(() => { lock (pushed) return pushed.Count >= 2; });

        lock (pushed)
        {
            pushed.Select(n => n.Id).Distinct().ShouldHaveSingleItem();
            pushed[^1].Count.ShouldBe(2);
            pushed[^1].Body.ShouldBe("two");
        }
    }

    [Fact]
    public async Task Anonymous_connections_are_rejected()
    {
        await using var hub = Connect(accessToken: null);

        var error = await Should.ThrowAsync<HttpRequestException>(() => hub.StartAsync());
        error.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + Timeout;
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException("The expected realtime events didn't arrive.");
            await Task.Delay(50);
        }
    }
}
