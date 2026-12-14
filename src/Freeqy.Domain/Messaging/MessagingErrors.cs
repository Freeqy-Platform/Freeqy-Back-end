using Freeqy.Domain.Common;

namespace Freeqy.Domain.Messaging;

public static class MessagingErrors
{
    public static readonly Error NotFound = Error.NotFound("Conversation.NotFound", "Conversation not found.");
    public static readonly Error ReadOnly = Error.Forbidden("Conversation.ReadOnly", "You can read this conversation but can't post in it anymore.");
    public static readonly Error CannotMessageYourself = Error.Validation("Conversation.CannotMessageYourself", "You can't start a conversation with yourself.");
    public static readonly Error UserNotFound = Error.NotFound("Conversation.UserNotFound", "The user wasn't found.");

    public static readonly Error MessageNotFound = Error.NotFound("Message.NotFound", "Message not found.");
    public static readonly Error NotYourMessage = Error.Forbidden("Message.NotYourMessage", "Only the author can change this message.");
    public static readonly Error EditWindowClosed = Error.Conflict(
        "Message.EditWindowClosed", $"Messages can only be edited or deleted within {(int)Message.EditWindow.TotalMinutes} minutes of sending.");
    public static readonly Error EmptyMessage = Error.Validation("Message.Empty", "Write a message or attach a file.");
    public static readonly Error TooManyAttachments = Error.Validation("Message.TooManyAttachments", $"A message can have at most {Message.MaxAttachments} files.");
    public static readonly Error MessageDeleted = Error.Conflict("Message.Deleted", "This message was deleted.");

    public static readonly Error ChannelNotAllowed = Error.Forbidden("Channel.NotAllowed", "Only the project's Owner or Leads can manage channels.");
    public static readonly Error NotAChannel = Error.NotFound("Channel.NotFound", "Channel not found.");
    public static readonly Error DuplicateChannelName = Error.Conflict("Channel.DuplicateName", "The project already has a channel with this name.");
    public static readonly Error TooManyChannels = Error.Conflict("Channel.TooMany", $"A project can have at most {Conversation.MaxChannelsPerProject} channels.");
    public static readonly Error ChannelArchived = Error.Conflict("Channel.Archived", "This channel is archived.");
    public static readonly Error NotPrivateChannel = Error.Conflict("Channel.NotPrivate", "Members of public channels follow the project's members automatically.");
    public static readonly Error NotProjectParticipant = Error.Validation("Channel.NotProjectParticipant", "Only the project's participants can be added to its channels.");
    public static readonly Error AlreadyInChannel = Error.Conflict("Channel.AlreadyMember", "This user is already in the channel.");
    public static readonly Error NotInChannel = Error.NotFound("Channel.MemberNotFound", "This user isn't in the channel.");
}
