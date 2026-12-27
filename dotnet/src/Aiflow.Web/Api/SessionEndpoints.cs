using Aiflow.Server.Audit;
using Aiflow.Server.Auth;
using Aiflow.Server.Chats;
using Aiflow.Server.Push;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;

namespace Aiflow.Server.Api;

public static class SessionEndpoints
{
    /// <summary>
    /// <c>GET /api/session</c>: the user and the antiforgery token for <c>X-Aiflow-Token</c>;
    /// <c>POST /api/logout</c>: ends the session and the notifications of its browser.
    /// </summary>
    public static RouteGroupBuilder MapSessionEndpoints(this RouteGroupBuilder api)
    {
        api.MapGet("/session", (HttpContext context, IAntiforgery antiforgery) =>
        {
            var user = context.User;
            var tokens = antiforgery.GetAndStoreTokens(context);
            return Results.Json(new SessionDto(
                AuditLog.ActorOf(user),
                user.FindFirst("name")?.Value,
                tokens.RequestToken!));
        });

        api.MapPost("/logout", async (HttpContext context, AuditLog audit, ChatHub chats, PushDevices devices) =>
        {
            var user = context.User;
            var (signIn, _) = await ChatEndpoints.SignInOf(context);
            await devices.RemoveSignInAsync(signIn, context.RequestAborted);
            await context.SignOutAsync(AuthSetup.CookieScheme);
            chats.EndSignIn(signIn);
            await audit.WriteAsync(context, user, "logout", null);
            return Results.Json(new { });
        });

        return api;
    }

    public sealed record SessionDto(string User, string? Name, string Token);
}
