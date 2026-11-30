using System.Net;
using System.Net.Sockets;

namespace TelegramGateway;

public static class RouteHttp
{
    private static SocketsHttpHandler Handler() => new()
    {
        AllowAutoRedirect = false,
        UseProxy = false,
        UseCookies = false,
        ConnectTimeout = TimeSpan.FromSeconds(5)
    };

    public static HttpClient CreateClient() => new(Handler()) { Timeout = Timeout.InfiniteTimeSpan };

    public static HttpClient CreateWebhookClient()
    {
        var handler = Handler();
        handler.PooledConnectionLifetime = TimeSpan.Zero;
        // Bound DNS and TCP inside the callback, where a timeout is provably pre-send.
        handler.ConnectTimeout = Timeout.InfiniteTimeSpan;
        handler.ConnectCallback = ConnectPublicAsync;
        return new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
    }

    internal static Uri WebhookUri(string value)
    {
        if (value.Length > 2048 || value.Any(c => c <= ' ' || c == '\\') ||
            !Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme != "https" ||
            uri.Port != 443 || uri.UserInfo.Length != 0 || value.Contains('#') || uri.Host.Contains('%'))
            throw new RouteDeliveryException("rejected", "webhook_invalid_url");

        var host = uri.IdnHost.TrimEnd('.');
        var valid = IPAddress.TryParse(host, out var address) ? IsPublic(address) :
            uri.HostNameType == UriHostNameType.Dns && host.Contains('.') &&
            !new[] { ".localhost", ".local", ".localdomain", ".internal" }.Any(suffix =>
                host.EndsWith(suffix, StringComparison.OrdinalIgnoreCase));
        if (!valid)
            throw new RouteDeliveryException("rejected", "webhook_invalid_host");
        return uri;
    }

    // Restrict outbound webhook TCP connections to routable unicast addresses.
    private static readonly IPNetwork[] ExcludedV4 = Networks(
        "0.0.0.0/8", "10.0.0.0/8", "100.64.0.0/10", "127.0.0.0/8", "169.254.0.0/16",
        "172.16.0.0/12", "192.0.0.0/24", "192.0.2.0/24", "192.88.99.0/24", "192.168.0.0/16",
        "198.18.0.0/15", "198.51.100.0/24", "203.0.113.0/24", "224.0.0.0/4", "240.0.0.0/4");
    private static readonly IPNetwork GlobalV6 = IPNetwork.Parse("2000::/3");
    private static readonly IPNetwork[] ExcludedV6 = Networks("2001::/23", "2001:db8::/32", "2002::/16", "3fff::/20");
    private static IPNetwork[] Networks(params string[] ranges) => ranges.Select(IPNetwork.Parse).ToArray();

    internal static bool IsPublic(IPAddress ip) => ip.AddressFamily switch
    {
        AddressFamily.InterNetwork => !ExcludedV4.Any(n => n.Contains(ip)),
        AddressFamily.InterNetworkV6 => ip.ScopeId == 0 && GlobalV6.Contains(ip) && !ExcludedV6.Any(n => n.Contains(ip)),
        _ => false
    };

    private static async ValueTask<Stream> ConnectPublicAsync(SocketsHttpConnectionContext context, CancellationToken ct)
    {
        // Validate the entire DNS answer and dial the selected IP itself. TLS still verifies the URL host.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        IPAddress[] addresses;
        try
        {
            addresses = await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, deadline.Token);
        }
        catch (Exception e) when (e is SocketException || e is OperationCanceledException && !ct.IsCancellationRequested)
        {
            throw new RouteDeliveryException("retryable", "webhook_dns_unavailable");
        }
        if (addresses.Length == 0)
            throw new RouteDeliveryException("retryable", "webhook_dns_unavailable");
        if (addresses.Length > 16 || addresses.Any(ip => !IsPublic(ip)))
            throw new RouteDeliveryException("rejected", "webhook_nonpublic_address");
        var address = addresses[0];
        var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(new IPEndPoint(address, context.DnsEndPoint.Port), deadline.Token);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch (Exception e) when (e is SocketException || e is OperationCanceledException && !ct.IsCancellationRequested)
        {
            socket.Dispose();
            throw new RouteDeliveryException("retryable", "webhook_connect_unavailable");
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}
