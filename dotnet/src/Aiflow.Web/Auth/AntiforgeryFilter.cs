using Microsoft.AspNetCore.Antiforgery;

namespace Aiflow.Server.Auth;

/// <summary>
/// Validates the antiforgery token (header <see cref="AuthSetup.AntiforgeryHeader"/>) on every state-changing
/// request. The built-in antiforgery middleware checks only form endpoints, the user API takes JSON.
/// </summary>
public sealed class AntiforgeryFilter(IAntiforgery antiforgery) : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var method = context.HttpContext.Request.Method;
        if (!HttpMethods.IsGet(method) && !HttpMethods.IsHead(method) && !HttpMethods.IsOptions(method))
        {
            var headers = context.HttpContext.Request.Headers;
            if (!headers.ContainsKey(AuthSetup.AntiforgeryHeader)
                && headers.TryGetValue(AuthSetup.LegacyAntiforgeryHeader, out var legacyToken)
                && legacyToken.Count > 0)
            {
                headers[AuthSetup.AntiforgeryHeader] = legacyToken;
            }

            try
            {
                await antiforgery.ValidateRequestAsync(context.HttpContext);
            }
            catch (AntiforgeryValidationException)
            {
                return ApiError.Result(
                    StatusCodes.Status400BadRequest,
                    "antiforgery",
                    $"Missing or invalid {AuthSetup.AntiforgeryHeader} header; get the token from GET /api/session.");
            }
        }

        return await next(context);
    }
}
