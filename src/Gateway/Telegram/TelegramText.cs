using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

namespace TelegramGateway;

// Telegram sendMessage takes plain text here. Keep the separators in the payload
// and count Unicode scalars, never UTF-16 code units or JSON escape sequences.
internal sealed class TelegramText(string text, JsonObject? progress = null, bool agentHeader = false)
{
    internal const int PartLimit = 4096;
    internal const int MaxLength = 65536;
    internal const int MaxJsonBytes = 1024 * 1024;

    internal JsonObject? Receipt { get; private set; } = progress;

    internal static bool Valid([NotNullWhen(true)] string? value) => !string.IsNullOrWhiteSpace(value) &&
        !value.Contains('\0') && value.EnumerateRunes().Count() <= MaxLength;

    private static List<string> Split(string value, bool agentHeader)
    {
        if (value.EnumerateRunes().Count() <= PartLimit) return [value];
        var parts = new List<string>();
        // The generated "Для @bot:" header belongs with the first paragraph.
        int headerLength = agentHeader ? value.IndexOf('\n') + 1 : 0;
        int start = 0;
        while (start < value.Length)
        {
            int pos = start, remaining = PartLimit, paragraph = 0, line = 0, space = 0;
            bool content = false, afterLine = false;
            while (pos < value.Length && remaining > 0)
            {
                int length = StringInfo.GetNextTextElementLength(value.AsSpan(pos));
                var element = value.AsSpan(pos, length);
                int size = 0;
                foreach (var rune in element.EnumerateRunes()) size++;
                if (size > remaining) break;
                remaining -= size;
                pos += length;
                if (pos <= headerLength) continue;
                if (!char.IsWhiteSpace(element[0]))
                {
                    content = true;
                    afterLine = false;
                }
                else if (content)
                {
                    space = pos;
                    if (element[0] is '\n' or '\r')
                    {
                        line = pos;
                        if (afterLine) paragraph = pos;
                        afterLine = true;
                    }
                }
            }
            if (pos == value.Length)
            {
                parts.Add(value[start..]);
                break;
            }
            if (pos == start)
            {
                // A pathological combining sequence exceeds the entire Telegram limit.
                foreach (var rune in value.AsSpan(start).EnumerateRunes())
                {
                    pos += rune.Utf16SequenceLength;
                    if (--remaining == 0) break;
                }
            }
            // If only whitespace would remain, keep the last text element with it.
            int end = paragraph > start ? paragraph : line > start ? line : space > start ? space : pos;
            if (value.AsSpan(end).IsWhiteSpace())
            {
                end = start + StringInfo.ParseCombiningCharacters(value[start..end].TrimEnd())[^1];
            }
            if (end == start) throw new TelegramRejectedException("Unsendable Telegram text.");
            parts.Add(value[start..end]);
            start = end;
        }
        if (parts.Any(string.IsNullOrWhiteSpace))
            throw new TelegramRejectedException("Unsendable Telegram text.");
        return parts;
    }

    internal async Task SendAsync(Func<string, Task<JsonObject>> send, Action<JsonObject> checkpoint)
    {
        var parts = Split(text, agentHeader);
        if (parts.Count == 1)
        {
            Receipt = await send(parts[0]);
            return;
        }
        // The promise of a successful send covers the entire logical message.
        // Persist each confirmed prefix before attempting the next POST. The last
        // ID is committed together with the terminal state and local routing.
        var ids = Receipt?["message_ids"]?.AsArray() ?? new JsonArray();
        for (int i = ids.Count; i < parts.Count; i++)
        {
            var part = await send(parts[i]);
            ids.Add((long)part["message_id"]!);
            if (Receipt is null)
            {
                Receipt = part;
                Receipt["message_ids"] = ids;
                Receipt["part_count"] = parts.Count;
            }
            if (i + 1 < parts.Count) checkpoint(Receipt);
        }
    }
}

public sealed partial class GatewayStore
{
    // getUpdates can beat the HTTP response to sendMessage. Only a peer batch
    // from an active multipart sender needs to wait for its confirmed IDs.
    private readonly Dictionary<TaskCompletionSource, long> pendingTexts = [];

    private sealed class PendingText(GatewayStore store, TaskCompletionSource completion) : IDisposable
    {
        public void Dispose()
        {
            lock (store.gate) store.pendingTexts.Remove(completion);
            completion.SetResult();
        }
    }

    internal IDisposable? TrackText(BotConfig bot, string text)
    {
        if (text.Length <= TelegramText.PartLimit || bot.Options["expected_bot_id"] is not { } sender) return null;
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (gate) pendingTexts.Add(completion, TelegramIngress.Number(sender, 1, TelegramIngress.MaxId));
        return new PendingText(this, completion);
    }

    internal Task WaitForTextReceipts(TelegramBatch batch, CancellationToken ct)
    {
        lock (gate)
        {
            if (pendingTexts.Count == 0) return Task.CompletedTask;
            return Task.WhenAll(pendingTexts.Where(p => batch.Events.Any(ev =>
                (long?)ev["data"]?["sender_id"] == p.Value)).Select(p => p.Key.Task)).WaitAsync(ct);
        }
    }

    private bool IsTextPartEcho(JsonObject envelope) =>
        (string?)envelope["type"] == "telegram.message.created" && envelope["data"] is JsonObject data &&
        (string?)data["provenance"] == "telegram" && data["sender_id"] is { } sender &&
        Scalar("SELECT 1 FROM telegram_text_parts WHERE chat=$p0 AND mid=$p1 AND sender=$p2",
            (long)data["chat_id"]!, (long)data["message_id"]!, (long)sender) != null;
}
