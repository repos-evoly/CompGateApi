using CompGateApi.Data.Context;
using CompGateApi.Data.Models;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace CompGateApi.Extensions;

public static class AuditLoggingExtensions
{
    public static void UseAuditLogging(this IApplicationBuilder app) => app.Use(async (ctx, next) =>
    {
        if (!ctx.Request.Path.StartsWithSegments("/api")) { await next(); return; }
        var start = Stopwatch.GetTimestamp();
        var status = 500;
        try
        {
            await next();
            status = ctx.Response.StatusCode;
        }
        finally
        {
            await Write(ctx, status, (long)Stopwatch.GetElapsedTime(start).TotalMilliseconds);
        }
    });

    public static void UseAuditBeforeWrite(this IApplicationBuilder app) => app.Use(async (ctx, next) =>
    {
        ctx.Items["AuthorizedEndpoint"] = true;
        if (ctx.Request.Path.StartsWithSegments("/api") && ctx.User.Identity?.IsAuthenticated == true &&
            ctx.Request.Method is "POST" or "PUT" or "PATCH" or "DELETE" && !await Write(ctx, null, 0))
        {
            ctx.Response.StatusCode = 503;
            await ctx.Response.WriteAsJsonAsync(new { message = "Audit service unavailable. Request was not processed." });
            return;
        }
        await next();
    });

    private static async Task<bool> Write(HttpContext ctx, int? status, long duration)
    {
        try
        {
            await using var scope = ctx.RequestServices.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<CompGateApiDbContext>();
            string? Claim(string key) => ctx.User.FindFirst(key)?.Value;
            var sid = Claim("sessionId");
            var route = (ctx.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText ?? "unmatched";
            var transaction = ctx.Items["TransactionId"]?.ToString() ?? ctx.Request.RouteValues["id"]?.ToString();
            var authenticated = ctx.User.Identity?.IsAuthenticated == true;
            db.AuditLogs.Add(new AuditLog {
                CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow,
                CorrelationId = ctx.Items["AuditTrace"] as string,
                SessionCorrelationId = sid == null ? null : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sid))),
                TokenId = Claim("jti"), DeviceCorrelationId = Claim("device_ref"),
                LoginEventId = int.TryParse(Claim("login_event"), out var login) ? login : null,
                AuthUserId = int.TryParse(Claim("nameid") ?? Claim("sub"), out var uid) ? uid : null,
                AppUserId = ctx.Items["AppUserId"] as int?, CompanyId = ctx.Items["CompanyId"] as int?,
                MfaVerifiedAt = long.TryParse(Claim("auth_time"), out var time) ? DateTimeOffset.FromUnixTimeSeconds(time) : null,
                ClientType = Claim("client_type"), Role = Claim("role"),
                Method = ctx.Request.Method[..Math.Min(10,ctx.Request.Method.Length)], Path = route,
                Ip = ctx.Connection.RemoteIpAddress?.ToString(), ClientIpAddress = ctx.Items["VerifiedClientIp"] as string,
                ClientPort = ctx.Items["ClientPort"] as int?, WafRequestId = ctx.Items["WafRequestId"] as string,
                StatusCode = status ?? 0, DurationMs = duration,
                AuthenticationStatus = authenticated ? "authenticated" : ctx.Request.Headers.ContainsKey("Authorization") ? "unverified" : "anonymous",
                AuthorizationStatus = status is 401 or 403 ? "denied" : ctx.Items.ContainsKey("AuthorizedEndpoint") ? "passed" : "not_completed",
                BusinessOutcome = status == null ? "started" : ctx.Items.ContainsKey("TransactionFailure") ? "denied" : status >= 400 ? "http_error" : "http_completed",
                FailureCode = ctx.Items["TransactionFailure"] as string ?? (ctx.Items["BrowserProofRejected"] is true ? "BROWSER_PROOF_REJECTED" : status >= 400 ? $"HTTP_{status}" : null),
                TransactionId = long.TryParse(transaction, out _) ? transaction : null, BankReference = ctx.Items["BankReference"] as string ?? Activity.Current?.GetTagItem("bank.reference") as string
            });
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await db.SaveChangesAsync(timeout.Token);
            return true;
        }
        catch (Exception e)
        {
            ctx.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("SecurityAudit")
                .LogCritical("Audit write failed {Trace} {ErrorType}", ctx.TraceIdentifier, e.GetType().Name);
            return false;
        }
    }
}
