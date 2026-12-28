using System.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace CompGateApi.Core.Startup;

internal static class CompAuthSessionValidation
{
    internal static async Task<bool> CheckAsync(HttpContext context, bool completion = false)
    {
        var authorization = context.Request.Headers.Authorization.ToString();
        if (!authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) return false;

        var factory = context.RequestServices.GetRequiredService<IHttpClientFactory>();
        using var client = factory.CreateClient("AuthApi");
        using var request = completion
            ? new HttpRequestMessage(HttpMethod.Post, "api/auth/browser-proof/consume")
            : new HttpRequestMessage(HttpMethod.Get, "api/auth/session/validate");
        if (!completion) request.Headers.TryAddWithoutValidation("Authorization", authorization);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (response.StatusCode == HttpStatusCode.NoContent) return true;
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden) return false;
        }
        catch (HttpRequestException) { }
        catch (OperationCanceledException) when (!context.RequestAborted.IsCancellationRequested) { }
        context.Items["SessionCheckUnavailable"] = true;
        return false;
    }
}
