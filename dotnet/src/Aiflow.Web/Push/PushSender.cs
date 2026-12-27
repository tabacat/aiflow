using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using Aiflow.Server.Data;
using Aiflow.Server.Options;
using Microsoft.Extensions.Options;

namespace Aiflow.Server.Push;

public enum PushOutcome
{
    Sent,

    /// <summary>The browser has ended the subscription.</summary>
    Gone,

    /// <summary>The push service cannot take it now.</summary>
    Retry,

    /// <summary>It never takes this message.</summary>
    Refused,
}

/// <param name="Reason">Why it was not sent: the host and the answer, never the address of the device.</param>
/// <param name="After">When the push service wants the next try.</param>
public sealed record PushResult(PushOutcome Outcome, string? Reason = null, TimeSpan? After = null);

/// <summary>The connections to the push services; the tests give their own.</summary>
public sealed class PushHttp(HttpMessageHandler handler) : IDisposable
{
    public HttpClient Client { get; } = new(handler) { Timeout = TimeSpan.FromSeconds(10) };

    /// <summary>No redirect: it could lead to a host that is not allowed.</summary>
    public static PushHttp Create() => new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
    });

    public void Dispose() => Client.Dispose();
}

/// <summary>Sends one message to one device (RFC 8030).</summary>
public sealed class PushSender(PushHttp http, PushKey key, PushHosts hosts, IOptions<AiflowOptions> options, TimeProvider time)
{
    public async Task<PushResult> SendAsync(PushDevice device, PushMessage message, CancellationToken ct)
    {
        if (PushHosts.AddressOf(device.Endpoint) is not { } address)
        {
            return new PushResult(PushOutcome.Refused, "The address of the subscription is not valid.");
        }

        var host = address.IdnHost;
        if (!hosts.Allows(address))
        {
            return new PushResult(PushOutcome.Refused, $"{host}: not in Aiflow:PushHosts");
        }

        if (options.Value.PublicOrigin is not { Length: > 0 } origin)
        {
            return new PushResult(PushOutcome.Refused, "Aiflow:PublicOrigin is not set on the server.");
        }

        var now = time.GetUtcNow();
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, address)
            {
                Content = new ByteArrayContent(PushEncryption.Encrypt(Encoding.UTF8.GetBytes(message.Payload), device.P256dh, device.Auth)),
            };
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            request.Content.Headers.ContentEncoding.Add("aes128gcm");
            request.Headers.TryAddWithoutValidation("Authorization", key.Authorization(address.GetLeftPart(UriPartial.Authority), origin, now));
            var left = Math.Max(0, (long)(message.ExpiresAt - now.UtcDateTime).TotalSeconds);
            request.Headers.Add("TTL", left.ToString(CultureInfo.InvariantCulture));
            request.Headers.Add("Urgency", "high");
            request.Headers.Add("Topic", message.Topic);
            using var response = await http.Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            return ResultOf(response, host, now);
        }
        catch (HttpRequestException e)
        {
            return new PushResult(PushOutcome.Retry, $"{host}: {e.HttpRequestError}");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new PushResult(PushOutcome.Retry, $"{host}: no answer in time");
        }
        catch (CryptographicException e)
        {
            return new PushResult(PushOutcome.Refused, e.Message);
        }
    }

    private static PushResult ResultOf(HttpResponseMessage response, string host, DateTimeOffset now)
    {
        var status = response.StatusCode;
        if (response.IsSuccessStatusCode)
        {
            return new PushResult(PushOutcome.Sent);
        }

        var reason = $"{host}: HTTP {(int)status}";
        if (status is HttpStatusCode.NotFound or HttpStatusCode.Gone)
        {
            return new PushResult(PushOutcome.Gone, reason);
        }

        var after = response.Headers.RetryAfter;
        return status == HttpStatusCode.TooManyRequests || (int)status >= 500
            ? new PushResult(PushOutcome.Retry, reason, after?.Delta ?? (after?.Date is { } date ? date - now : null))
            : new PushResult(PushOutcome.Refused, reason);
    }
}
