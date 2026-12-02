using System.Net;
using System.Text.Json.Serialization;
using Freeqy.Api.IntegrationTests.Infrastructure;
using Freeqy.Application.Features.Messaging;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;

namespace Freeqy.Api.IntegrationTests.Messaging;

[Collection(ApiCollection.Name)]
public sealed class ChatHubTests(FreeqyApiFactory factory)
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private HubConnection Connect(string? accessToken) =>
        new HubConnectionBuilder()
            .WithUrl(new Uri(factory.Server.BaseAddress, "hubs/chat"), options =>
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
    public async Task Participants_get_messages_and_typing_in_realtime()
    {
        var ali = await factory.CreateUserAsync();
        var mona = await factory.CreateUserAsync();
        var conversationId = await MessagingScenario.StartDm(ali, mona);

        await using var aliHub = await ConnectAsync(ali);
        await using var monaHub = await ConnectAsync(mona);

        var received = new TaskCompletionSource<MessageResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        var typing = new TaskCompletionSource<(Guid, Guid)>(TaskCreationOptions.RunContinuationsAsynchronously);
        monaHub.On<MessageResponse>("MessageReceived", m => received.TrySetResult(m));
        monaHub.On<Guid, Guid>("UserTyping", (c, u) => typing.TrySetResult((c, u)));

        await aliHub.InvokeAsync("JoinConversation", conversationId);
        await monaHub.InvokeAsync("JoinConversation", conversationId);

        await aliHub.InvokeAsync("Typing", conversationId);
        (await typing.Task.WaitAsync(Timeout)).ShouldBe((conversationId, ali.Id));

        var sent = await MessagingScenario.Post(ali, conversationId, "realtime hello");
        var message = await received.Task.WaitAsync(Timeout);
        message.Id.ShouldBe(sent.Id);
        message.Content.ShouldBe("realtime hello");
        message.SenderId.ShouldBe(ali.Id);
    }

    [Fact]
    public async Task Non_participants_cannot_join_a_conversation()
    {
        var ali = await factory.CreateUserAsync();
        var mona = await factory.CreateUserAsync();
        var outsider = await factory.CreateUserAsync();
        var conversationId = await MessagingScenario.StartDm(ali, mona);

        await using var hub = await ConnectAsync(outsider);

        await Should.ThrowAsync<HubException>(() => hub.InvokeAsync("JoinConversation", conversationId));
        await Should.ThrowAsync<HubException>(() => hub.InvokeAsync("Typing", conversationId));
    }

    [Fact]
    public async Task Anonymous_connections_are_rejected()
    {
        await using var hub = Connect(accessToken: null);

        var error = await Should.ThrowAsync<HttpRequestException>(() => hub.StartAsync());
        error.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Removed_members_leave_the_group()
    {
        var owner = await factory.CreateUserAsync();
        var mona = await factory.CreateUserAsync();
        var teamId = await MessagingScenario.CreateTeam(owner);
        await MessagingScenario.JoinTeam(owner, teamId, mona, "Member");
        var conversationId = (await MessagingScenario.Conversations(mona, "type=Team")).Items.Single().Id;

        await using var monaHub = await ConnectAsync(mona);
        var removed = new TaskCompletionSource<Guid>(TaskCreationOptions.RunContinuationsAsynchronously);
        var messages = new List<string?>();
        monaHub.On<Guid>("RemovedFromConversation", id => removed.TrySetResult(id));
        monaHub.On<MessageResponse>("MessageReceived", m => { lock (messages) messages.Add(m.Content); });
        await monaHub.InvokeAsync("JoinConversation", conversationId);

        await MessagingScenario.Post(owner, conversationId, "before");
        (await owner.Client.DeleteAsync($"/api/v1/teams/{teamId}/members/{mona.Id}")).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await removed.Task.WaitAsync(Timeout)).ShouldBe(conversationId);

        await MessagingScenario.Post(owner, conversationId, "after");
        await Task.Delay(TimeSpan.FromSeconds(1));

        lock (messages)
            messages.ShouldBe(["before"]);
        await Should.ThrowAsync<HubException>(() => monaHub.InvokeAsync("JoinConversation", conversationId));
    }
}
