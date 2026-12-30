using System.Net;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace TelegramGateway;

public sealed class WebhookAdapter(HttpClient http) : IRouteAdapter
{
    public string Type => "webhook";
    private static readonly JsonSerializerOptions WireJson = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public async Task<RouteResult> DeliverAsync(DeliveryContext context, CancellationToken ct)
    {
        var options = context.Route.Options;
        var uri = RouteOptions.WebhookDestination(options);
        var body = context.Event.ToJsonString(WireJson);
        var limit = (string?)context.Event["data"]?["provenance"] == "gateway_bot" ? TelegramText.MaxJsonBytes : 65536;
        if (Encoding.UTF8.GetByteCount(body) > limit)
            throw new RouteDeliveryException("rejected", "webhook_body_too_large");

        using var request = new HttpRequestMessage(HttpMethod.Post, uri);
        RouteOptions.AuthorizeWebhook(request.Headers, options);
        request.Headers.Add("Idempotency-Key", context.DeliveryId);
        request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        using var deadline = RouteOptions.Deadline(options, 20, ct);
        try
        {
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            var status = (int)response.StatusCode;
            if ((string?)options["accept_status"] == "200" && response.IsSuccessStatusCode && status != 200)
                throw new RouteDeliveryException("unknown", "webhook_unexpected_ack");
            if (response.IsSuccessStatusCode)
                return new RouteResult(new JsonObject { ["http_status"] = status, ["accepted"] = true });
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
                throw new RouteDeliveryException("retryable", "webhook_rate_limited", RouteOptions.RetryDelay(response.Headers));
            throw new RouteDeliveryException(status is >= 400 and < 500 ? "rejected" : "unknown", "webhook_http_" + status);
        }
        catch (HttpRequestException ex) when (ex.InnerException is RouteDeliveryException)
        {
            throw (RouteDeliveryException)ex.InnerException;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException ||
            ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            // A timeout/reset/5xx can follow acceptance. Idempotency-Key support is receiver-specific.
            throw new RouteDeliveryException("unknown", "webhook_transport_unconfirmed");
        }
    }
}
