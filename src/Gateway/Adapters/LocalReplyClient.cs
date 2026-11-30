using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace TelegramGateway;

public sealed class LocalReplyClient(HttpClient http)
{
    // The caller commits the generated text and delivery ID before attempting this request.
    public async Task<JsonObject> SubmitAsync(DeliveryContext context, string text, CancellationToken ct)
    {
        if (!Uri.TryCreate(context.ApiBase, UriKind.Absolute, out var local) || local.Scheme != "http" ||
            local.Host != "127.0.0.1" || local.UserInfo.Length > 0 || local.Query.Length > 0 || local.Fragment.Length > 0)
            throw new RouteDeliveryException("rejected", "invalid_local_api");
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(local, "/local/reply"));
        request.Headers.Authorization = RouteOptions.Bearer(context.Route.Options, "reply_token_env");
        request.Content = JsonContent.Create(new
        {
            eventId = context.Event["eventId"]!.GetValue<string>(), text, reply_id = context.DeliveryId
        });
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(45));
        try
        {
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
                throw new RouteDeliveryException("retryable", "local_reply_rate_limited", RouteOptions.RetryDelay(response.Headers));
            if (!response.IsSuccessStatusCode)
                throw new RouteDeliveryException((int)response.StatusCode >= 500 ? "retryable" : "rejected", "local_reply_http_" + (int)response.StatusCode);
            var result = await RouteOptions.ReadJsonAsync(response.Content, 65536, deadline.Token);
            if (result["status"]?.GetValue<string>() == "sent" && result["receipt"] is JsonObject)
                return result;
            var status = result["status"]?.GetValue<string>();
            throw new RouteDeliveryException(status is "pending" or "sending" ? "retryable" : "unknown", "local_reply_unconfirmed");
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException or InvalidOperationException ||
            ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            // This local endpoint binds the stable key durably before sending to Telegram.
            throw new RouteDeliveryException("retryable", "local_api_unavailable");
        }
    }
}
