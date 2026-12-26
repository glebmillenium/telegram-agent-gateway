using System.Text.Json.Nodes;

namespace TelegramGateway;

public sealed partial class TelegramTransport
{
    internal const string DeliveryReactionEmoji = "👀";

    // This is a receipt from the gateway route, never an assertion of model attention.
    internal async Task SetDeliveryReactionAsync(BotConfig bot, StoredEvent message, CancellationToken ct)
    {
        if (!EventAccess.Allows(store, bot, message) || message.Envelope["data"] is not JsonObject data)
            throw new TelegramRejectedException("Telegram delivery reaction is not authorized.");
        var endpoint = await VerifiedEndpointAsync(bot, ct);
        var request = new JsonObject
        {
            ["chat_id"] = TelegramIngress.Number(data["chat_id"], -TelegramIngress.MaxId, -1),
            ["message_id"] = TelegramIngress.Number(data["message_id"], 1, int.MaxValue),
            ["reaction"] = new JsonArray(new JsonObject { ["type"] = "emoji", ["emoji"] = DeliveryReactionEmoji }),
            ["is_big"] = false
        };
        var accepted = await RequestAsync(endpoint, "setMessageReaction", request, 8, ct);
        if (accepted is not JsonValue flag || !flag.TryGetValue<bool>(out var applied) || !applied)
            throw new TelegramUncertainException();
    }
}
