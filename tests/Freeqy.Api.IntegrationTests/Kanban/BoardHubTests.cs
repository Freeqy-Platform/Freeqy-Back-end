using System.Net;
using System.Text.Json.Serialization;
using Freeqy.Api.IntegrationTests.Infrastructure;
using Freeqy.Api.IntegrationTests.Messaging;
using Freeqy.Application.Features.Kanban;
using Freeqy.Domain.Kanban;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;

namespace Freeqy.Api.IntegrationTests.Kanban;

[Collection(ApiCollection.Name)]
public sealed class BoardHubTests(FreeqyApiFactory factory)
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    private readonly MessagingScenario _s = new(factory);

    private async Task<HubConnection> ConnectAsync(TestAccount user)
    {
        var connection = new HubConnectionBuilder()
            .WithUrl(new Uri(factory.Server.BaseAddress, "hubs/board"), options =>
            {
                // TestServer has no real sockets; long polling goes through its in-memory handler
                options.Transports = HttpTransportType.LongPolling;
                options.HttpMessageHandlerFactory = _ => factory.Server.CreateHandler();
                options.AccessTokenProvider = () => Task.FromResult(user.Client.DefaultRequestHeaders.Authorization!.Parameter);
            })
            .AddJsonProtocol(o => o.PayloadSerializerOptions.Converters.Add(new JsonStringEnumConverter()))
            .Build();
        await connection.StartAsync();
        return connection;
    }

    [Fact]
    public async Task Members_watching_the_board_get_task_events()
    {
        var owner = await factory.CreateUserAsync();
        var member = await factory.CreateUserAsync();
        var projectId = await _s.CreateProject(owner);
        await MessagingScenario.JoinProject(owner, projectId, member);

        await using var hub = await ConnectAsync(member);
        var upserted = new TaskCompletionSource<TaskCardResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        var moved = new TaskCompletionSource<(Guid, TaskItemStatus, int)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var deleted = new TaskCompletionSource<Guid>(TaskCreationOptions.RunContinuationsAsynchronously);
        hub.On<TaskCardResponse>("TaskUpserted", card => upserted.TrySetResult(card));
        hub.On<Guid, Guid, TaskItemStatus, int>("TaskMoved", (_, taskId, status, position) => moved.TrySetResult((taskId, status, position)));
        hub.On<Guid, Guid>("TaskDeleted", (_, taskId) => deleted.TrySetResult(taskId));
        await hub.InvokeAsync("JoinBoard", projectId);

        var taskId = await TasksScenario.Create(owner, projectId, new { title = "Live", assigneeIds = new[] { member.Id } });
        var card = await upserted.Task.WaitAsync(Timeout);
        card.Id.ShouldBe(taskId);
        card.Assignees.ShouldHaveSingleItem().UserId.ShouldBe(member.Id);

        (await owner.Client.PostJsonAsync($"/api/v1/tasks/{taskId}/move", new { status = "Review", position = 0 })).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await moved.Task.WaitAsync(Timeout)).ShouldBe((taskId, TaskItemStatus.Review, 0));

        (await owner.Client.DeleteAsync($"/api/v1/tasks/{taskId}")).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await deleted.Task.WaitAsync(Timeout)).ShouldBe(taskId);
    }

    [Fact]
    public async Task Outsiders_cannot_join_a_board_and_leaving_members_are_removed()
    {
        var owner = await factory.CreateUserAsync();
        var member = await factory.CreateUserAsync();
        var outsider = await factory.CreateUserAsync();
        var projectId = await _s.CreateProject(owner);
        await MessagingScenario.JoinProject(owner, projectId, member);

        await using var outsiderHub = await ConnectAsync(outsider);
        await Should.ThrowAsync<HubException>(() => outsiderHub.InvokeAsync("JoinBoard", projectId));

        await using var memberHub = await ConnectAsync(member);
        var removed = new TaskCompletionSource<Guid>(TaskCreationOptions.RunContinuationsAsynchronously);
        var leaked = 0;
        memberHub.On<Guid>("RemovedFromBoard", id => removed.TrySetResult(id));
        memberHub.On<TaskCardResponse>("TaskUpserted", _ => Interlocked.Increment(ref leaked));
        await memberHub.InvokeAsync("JoinBoard", projectId);

        (await member.Client.PostAsync($"/api/v1/projects/{projectId}/leave", null)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await removed.Task.WaitAsync(Timeout)).ShouldBe(projectId);

        await TasksScenario.Create(owner, projectId, new { title = "After leaving" });
        await Task.Delay(500);
        leaked.ShouldBe(0);
    }
}
