using GameShared.Networking;
using Xunit;

namespace Starforge.Tests;

public sealed class ChatProtocolTests
{
    [Fact]
    public void ClientChatMessage_AcceptsBoundedPlainText()
    {
        var message = new ClientChatMessage(NetworkMessageTypes.ChatMessage, 42, "Hello, pilots!");
        Assert.True(message.IsValid);
    }

    [Theory]
    [InlineData(0, "Hello")]
    [InlineData(42, "")]
    [InlineData(42, "   ")]
    [InlineData(42, "line one\nline two")]
    [InlineData(42, "line one\tline two")]
    public void ClientChatMessage_RejectsInvalidRequest(long requestId, string text)
    {
        var message = new ClientChatMessage(NetworkMessageTypes.ChatMessage, requestId, text);
        Assert.False(message.IsValid);
    }

    [Fact]
    public void ClientChatMessage_RejectsTextLongerThanProtocolLimit()
    {
        var message = new ClientChatMessage(
            NetworkMessageTypes.ChatMessage,
            43,
            new string('x', ClientChatMessage.MaximumTextLength + 1));

        Assert.False(message.IsValid);
    }

    [Fact]
    public void ClientChatMessage_RejectsUnexpectedMessageType()
    {
        var message = new ClientChatMessage("developerCommand", 44, "Hello");
        Assert.False(message.IsValid);
    }
}
