using System.Buffers.Text;
using System.Text.Json;
using Aiflow.Server.Audit;
using Aiflow.Server.Auth;
using Aiflow.Server.Chats;
using Aiflow.Server.Commands;
using Aiflow.Server.Data;
using Aiflow.Server.Nodes;
using Aiflow.Server.Options;
using Microsoft.Extensions.Options;

namespace Aiflow.Server.Push;

/// <summary>The notifications of the browser in front of the user: <c>/api/push</c>. A device of another user is <c>404</c>.</summary>
public static class PushEndpoints
{
    /// <summary>The test notification changes by itself after so long, as one of a task that no longer waits.</summary>
    public static readonly TimeSpan TestTime = TimeSpan.FromSeconds(60);

    private const int MaxBodyBytes = 128 * 1024;
    private const int MaxEndpoint = 2048;
    private const int MaxProjects = 500;
    private const int MaxProjectKey = 128;

    /// <summary>Must come before the 404 catch-all of <c>/api</c>.</summary>
    public static RouteGroupBuilder MapPushEndpoints(this RouteGroupBuilder api)
    {
        api.MapGet("/push", (PushKey key, IOptions<AiflowOptions> options) =>
            Configured(options.Value) ? Results.Json(new { public_key = key.Public }) : NotConfigured());
        api.MapPost("/push/devices", AddAsync);
        api.MapPost("/push/devices/sync", SyncAsync);
        api.MapPost("/push/devices/gone", GoneAsync);
        api.MapPatch("/push/devices/{id:guid}", ChangeAsync);
        api.MapDelete("/push/devices/{id:guid}", RemoveAsync);
        api.MapPost("/push/devices/{id:guid}/test", TestAsync);
        return api;
    }

    private static async Task<IResult> AddAsync(
        HttpContext context, PushDevices devices, PushHosts hosts, AuditLog audit, IOptions<AiflowOptions> options)
    {
        if (!Configured(options.Value))
        {
            return NotConfigured();
        }

        var (root, error) = await BodyReader.ReadObjectAsync(context, MaxBodyBytes);
        if (error is not null)
        {
            return ErrorOf(error);
        }

        if (Text(root, "endpoint") is not { Length: <= MaxEndpoint } endpoint || PushHosts.AddressOf(endpoint) is not { } address)
        {
            return Bad("endpoint must be an https address of a push service.");
        }

        if (!hosts.Allows(address))
        {
            return ApiError.Result(
                StatusCodes.Status400BadRequest, "push_host",
                $"The push service {address.IdnHost} is not in the list of allowed ones (Aiflow:PushHosts on the server).");
        }

        if (Bytes(root, "p256dh") is not { } p256dh || !PushEncryption.IsPublicKey(p256dh)
            || Bytes(root, "auth") is not { Length: PushEncryption.AuthBytes } auth)
        {
            return Bad("p256dh and auth must be the keys of the subscription, base64url.");
        }

        var device = await devices.AddAsync(await SignInOf(context), endpoint, p256dh, auth, context.RequestAborted);
        await audit.WriteAsync(context, context.User, "push.on", new { device = device.Id, host = address.IdnHost });
        return Results.Json(Dto(device), NodeProtocol.Json);
    }

    private static async Task<IResult> SyncAsync(HttpContext context, PushDevices devices)
    {
        var (root, error) = await BodyReader.ReadObjectAsync(context, MaxBodyBytes);
        if (error is not null)
        {
            return ErrorOf(error);
        }

        return Text(root, "endpoint") is { } endpoint
            && await devices.SyncAsync(await SignInOf(context), endpoint, context.RequestAborted) is { } device
                ? Results.Json(Dto(device), NodeProtocol.Json)
                : NotFound();
    }

    /// <summary>The service worker of the device says that it shows a notification no more.</summary>
    private static async Task<IResult> GoneAsync(HttpContext context, PushDevices devices)
    {
        var (root, error) = await BodyReader.ReadObjectAsync(context, MaxBodyBytes);
        if (error is not null)
        {
            return ErrorOf(error);
        }

        if (Text(root, "endpoint") is not { } endpoint || Text(root, "tag") is not { } tag)
        {
            return Bad("endpoint and tag must be strings.");
        }

        return await devices.GoneAsync(AuditLog.ActorOf(context.User), endpoint, tag, context.RequestAborted) ? Results.Json(new { }) : NotFound();
    }

    private static async Task<IResult> ChangeAsync(Guid id, HttpContext context, PushDevices devices)
    {
        var ct = context.RequestAborted;
        var (root, error) = await BodyReader.ReadObjectAsync(context, MaxBodyBytes);
        if (error is not null)
        {
            return ErrorOf(error);
        }

        if (await devices.FindAsync(AuditLog.ActorOf(context.User), id, ct) is not { } device)
        {
            return NotFound();
        }

        if (root.TryGetProperty("events", out var events))
        {
            if (Texts(events) is not { } groups || !groups.TrueForAll(PushEvents.Groups.ContainsKey))
            {
                return Bad($"events must be an array of: {string.Join(", ", PushEvents.Groups.Keys)}.");
            }

            device.Events = groups;
        }

        if (root.TryGetProperty("projects", out var projects))
        {
            var keys = Texts(projects);
            if (projects.ValueKind != JsonValueKind.Null && (keys is not { Count: <= MaxProjects } || keys.Exists(k => k.Length > MaxProjectKey)))
            {
                return Bad($"projects must be null or an array of at most {MaxProjects} project keys.");
            }

            device.Projects = keys;
        }

        await devices.SaveAsync(ct);
        return Results.Json(Dto(device), NodeProtocol.Json);
    }

    private static async Task<IResult> RemoveAsync(Guid id, HttpContext context, PushDevices devices, AuditLog audit)
    {
        if (!await devices.RemoveAsync(AuditLog.ActorOf(context.User), id, context.RequestAborted))
        {
            return NotFound();
        }

        await audit.WriteAsync(context, context.User, "push.off", new { device = id });
        return Results.Json(new { });
    }

    // the user waits for the answer, so it does not go through the queue
    private static async Task<IResult> TestAsync(
        Guid id, HttpContext context, PushDevices devices, PushSender sender, PushTexts texts, PushSignal signal, TimeProvider time)
    {
        var ct = context.RequestAborted;
        if (await devices.FindAsync(AuditLog.ActorOf(context.User), id, ct) is not { } device)
        {
            return NotFound();
        }

        var note = texts.Test();
        await devices.StartTestAsync(id, note, ct);
        var result = await sender.SendAsync(device, PushQueue.Message(id, note, time.GetUtcNow().UtcDateTime), ct);
        await devices.KeepResultAsync(id, result, ct);
        if (result.Outcome != PushOutcome.Sent)
        {
            await devices.DropTestAsync(id, note, ct);
            return ApiError.Result(StatusCodes.Status502BadGateway, "push_failed", $"The push service did not take the message. {result.Reason}");
        }

        await devices.FinishTestAsync(id, texts.TestOver(), TestTime, ct);
        signal.Wake();
        return Results.Json(new { });
    }

    private static async Task<PushSignIn> SignInOf(HttpContext context)
    {
        var (name, ends) = await ChatEndpoints.SignInOf(context);
        return new PushSignIn(AuditLog.ActorOf(context.User), name, ends);
    }

    private static DeviceDto Dto(PushDevice d) => new(d.Id, d.Events, d.Projects, d.LastError);

    private static string? Text(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static byte[]? Bytes(JsonElement root, string name)
    {
        try
        {
            return Text(root, name) is { } text ? Base64Url.DecodeFromChars(text) : null;
        }
        catch (FormatException)
        {
            return null;
        }
    }

    /// <summary>The different texts of an array; null when it is none.</summary>
    private static List<string>? Texts(JsonElement array) =>
        array.ValueKind == JsonValueKind.Array && array.EnumerateArray().All(v => v.ValueKind == JsonValueKind.String)
            ? array.EnumerateArray().Select(v => v.GetString()!).Distinct(StringComparer.Ordinal).ToList()
            : null;

    private static bool Configured(AiflowOptions options) => !string.IsNullOrWhiteSpace(options.PublicOrigin);

    private static IResult NotConfigured() =>
        ApiError.Result(StatusCodes.Status503ServiceUnavailable, "not_configured", "Aiflow:PublicOrigin is not set on the server.");

    private static IResult NotFound() => ApiError.Result(StatusCodes.Status404NotFound, "not_found", "No such device.");

    private static IResult Bad(string message) => ApiError.Result(StatusCodes.Status400BadRequest, "bad_request", message);

    private static IResult ErrorOf(BodyError error) => ApiError.Result(error.Status, error.Code, error.Message);

    public sealed record DeviceDto(Guid Id, IReadOnlyList<string> Events, IReadOnlyList<string>? Projects, string? LastError);
}
