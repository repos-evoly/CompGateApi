using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using CompGateApi.Abstractions;
using CompGateApi.Core.Startup;
using CompGateApi.Data.Context;
using CompGateApi.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace CompGateApi.Endpoints;

public sealed class TransactionAuthorizationEndpoints : IEndpoints
{
    public sealed record RetryAmount(int EntryId, decimal Salary);
    public sealed record Selection(int TransactionId, int[]? EntryIds = null,
        int[]? EmployeeIds = null, List<SalaryEntryUpsertDto>? Entries = null, RetryAmount[]? RetryAmounts = null);
    public sealed record Verification(Guid Id, string? Code);

    public void RegisterEndpoints(WebApplication app)
    {
        var group = app.MapGroup("/api/transaction-authorizations").RequireAuthorization("RequireCompanyUser");
        foreach (var op in new[] { "internal", "onepay", "lypay", "salary", "repost", "add" })
        {
            group.MapPost("/" + op, (HttpContext ctx, CompGateApiDbContext db, Selection input) =>
                    Prepare(ctx, db, op, input))
                .WithMetadata(new FinancialPermission(IsSalary(op) ? "canPostSalaryCycle" : "canPostTransfer"))
                .RequireAuthorization("FinancialPermission");
        }
        group.MapPost("/verify", Verify);
    }

    static bool IsSalary(string op) => op is "salary" or "repost" or "add";
    static string Hash(object value) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));

    static (int User, int Company, string Session) Identity(HttpContext ctx) =>
        ((int)ctx.Items["AppUserId"]!, (int)ctx.Items["CompanyId"]!,
            Hash(ctx.User.FindFirst("sessionId")?.Value ?? throw new UnauthorizedAccessException()));

    static IQueryable<TransactionAuthorization> Owned(HttpContext ctx, CompGateApiDbContext db)
    {
        var (user, company, session) = Identity(ctx);
        return db.TransactionAuthorizations.Where(x => x.UserId == user && x.CompanyId == company && x.SessionIdHash == session);
    }

    internal static async Task<IResult> Prepare(HttpContext ctx, CompGateApiDbContext db, string op, Selection input)
    {
        ctx.Response.Headers.CacheControl = "no-store";
        var (user, company, session) = Identity(ctx);
        ctx.Items["TransactionId"] = input.TransactionId;
        var review = await Review(db, company, op, input);
        if (review == null) return Results.Conflict(new { code = "TRANSACTION_UNAVAILABLE" });
        var now = DateTimeOffset.UtcNow;
        var row = new TransactionAuthorization
        {
            Id = Guid.NewGuid(), UserId = user, CompanyId = company, SessionIdHash = session,
            TransactionType = op, TransactionId = input.TransactionId, TransactionHash = Hash(review),
            CreatedAt = now, ExpiresAt = now.AddMinutes(2)
        };
        db.TransactionAuthorizations.Add(row);
        await db.SaveChangesAsync(ctx.RequestAborted);
        return Results.Ok(new { row.Id, row.ExpiresAt, review.Summary });
    }

    internal static async Task<IResult> Verify(HttpContext ctx, CompGateApiDbContext db, Verification input, IHttpClientFactory clients)
    {
        ctx.Response.Headers.CacheControl = "no-store";
        var row = await Owned(ctx, db).SingleOrDefaultAsync(x => x.Id == input.Id);
        if (row == null || row.Status != "Pending") return Results.Conflict();
        ctx.Items["TransactionId"] = row.TransactionId;
        if (row.ExpiresAt <= DateTimeOffset.UtcNow)
        {
            row.Status = "Expired";
            ctx.Items["TransactionFailure"] = "TX_EXPIRED";
            try { await db.SaveChangesAsync(); }
            catch (DbUpdateConcurrencyException) { return Results.Conflict(); }
            return Results.Ok(new { error = "expired" });
        }

        using var client = clients.CreateClient("AuthApi");
        using var request = new HttpRequestMessage(HttpMethod.Post, "api/auth/verify-transaction-2fa")
        {
            Content = JsonContent.Create(new { input.Code })
        };
        request.Headers.TryAddWithoutValidation("Authorization", ctx.Request.Headers.Authorization.ToString());
        using var response = await client.SendAsync(request, ctx.RequestAborted);
        var now = DateTimeOffset.UtcNow;
        string? grant = null;
        string? error = null;
        if (row.ExpiresAt <= now)
        {
            row.Status = "Expired";
            error = "expired";
        }
        else if (response.StatusCode == HttpStatusCode.NoContent)
        {
            grant = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            row.GrantHash = Hash(grant);
            row.Status = "Authorized";
            row.AuthorizedAt = now;
        }
        else if (response.StatusCode is HttpStatusCode.UnprocessableEntity or HttpStatusCode.TooManyRequests)
        {
            row.FailedAttempts++;
            var locked = row.FailedAttempts >= 3 || response.StatusCode == HttpStatusCode.TooManyRequests;
            if (locked) row.Status = "Failed";
            error = locked ? "locked" : "invalid";
        }
        else return Results.StatusCode(503);

        try { await db.SaveChangesAsync(); }
        catch (DbUpdateConcurrencyException) { return Results.Conflict(); }
        if (error != null) ctx.Items["TransactionFailure"] = "TX_" + error.ToUpperInvariant();
        return Results.Ok(new { grant, error });
    }

    internal static async ValueTask<object?> Execute(string op, EndpointFilterInvocationContext call, EndpointFilterDelegate next)
    {
        var ctx = call.HttpContext;
        var db = ctx.RequestServices.GetRequiredService<CompGateApiDbContext>();
        IResult Deny(string code, int status = 409)
        {
            ctx.Items["TransactionFailure"] = code;
            return Results.Json(new { success = false, code, status }, statusCode: status);
        }
        var grant = ctx.Request.Headers["X-Transaction-Authorization"].ToString();
        if (grant.Length != 64 || !int.TryParse(ctx.Request.RouteValues["id"]?.ToString(), out var id))
            return Deny("TRANSACTION_2FA_REQUIRED", 428);
        var digest = Hash(grant);
        var row = await Owned(ctx, db).SingleOrDefaultAsync(x => x.GrantHash == digest &&
            x.TransactionType == op && x.TransactionId == id && x.Status == "Authorized");
        if (row == null || row.ExpiresAt <= DateTimeOffset.UtcNow) return Deny("TX_INVALID_OR_EXPIRED");

        // Rowversion protects one grant. The unique filtered index also serializes
        // different grants for the same payment, including salary retries.
        row.ExecutingResource = (IsSalary(op) ? "salary" : op) + ":" + id;
        row.Status = "Consumed";
        row.ConsumedAt = DateTimeOffset.UtcNow;
        try { await db.SaveChangesAsync(ctx.RequestAborted); }
        catch (DbUpdateConcurrencyException) { return Deny("TX_ALREADY_CLAIMED"); }
        catch (DbUpdateException ex) when (ex.InnerException is Microsoft.Data.SqlClient.SqlException { Number: 2601 or 2627 })
        { return Deny("TX_ALREADY_CLAIMED"); }

        try
        {
            var retry = call.Arguments.OfType<SalaryRepostIdsRequestDto>().SingleOrDefault();
            var add = call.Arguments.OfType<SalaryCycleAddEntriesDto>().SingleOrDefault();
            var input = new Selection(id, retry?.EntryIds?.ToArray(), retry?.EmployeeIds?.ToArray(), add?.Entries);
            var review = await Review(db, row.CompanyId, op, input);
            if (review == null || row.TransactionHash != Hash(review) || row.ExpiresAt <= DateTimeOffset.UtcNow)
                return Deny("TRANSACTION_CHANGED_OR_EXPIRED");
            return await next(call);
        }
        finally
        {
            // Do not save unrelated tracked changes from a failed bank call.
            await db.TransactionAuthorizations.Where(x => x.Id == row.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.ExecutingResource, (string?)null));
        }
    }

    internal sealed record Snapshot(object Summary, object Details);

    internal static async Task<Snapshot?> Review(CompGateApiDbContext db, int company, string op, Selection input)
    {
        var id = input.TransactionId;
        if (op == "internal")
        {
            var t = await db.TransferRequests.SingleOrDefaultAsync(x => x.Id == id && x.CompanyId == company);
            if (t?.Status != "Pending") return null;
            var currency = t.CurrencyId switch { 1 => "LYD", 2 => "USD", 3 => "EUR", _ => null };
            if (currency == null) return null;
            var settings = await db.Settings.FirstOrDefaultAsync();
            if (settings == null || !CompGateApi.Core.Transfers.TransferCommissionAccounts.TryResolve(
                settings, currency, t.CommissionAmount, out var commissionAccount, out _)) return null;
            return new(new { t.FromAccount, t.ToAccount, t.Amount, currency, fee = t.CommissionAmount, t.CommissionOnRecipient },
                new { commissionAccount, t.Description, t.GroupId, t.TransactionCategoryId, t.EconomicSectorId, t.TransferMode, t.Rate });
        }
        if (op == "onepay")
        {
            var t = await db.OnePayTransfers.SingleOrDefaultAsync(x => x.Id == id && x.CompanyId == company);
            if (t?.Status != OnePayTransferStatus.PendingApproval) return null;
            return new(new { t.FromAccount, t.ToAccount, t.Amount, t.Currency, t.ToInstitutionName },
                new { t.RowVersion, t.ReferenceNo, t.ToInstitutionId, t.Description });
        }
        if (op == "lypay")
        {
            var t = await db.LyPayTransfers.SingleOrDefaultAsync(x => x.Id == id && x.CompanyId == company);
            if (t?.Status != LyPayTransferStatus.PendingApproval) return null;
            return new(new { t.FromAccount, t.ToAccount, t.Amount, t.Currency, t.ToInstitutionName },
                new { t.RowVersion, t.ReferenceNo, t.ToInstitutionId, t.Description });
        }
        if (!IsSalary(op)) return null;
        var cycle = await db.SalaryCycles.Include(c => c.Entries).ThenInclude(e => e.Employee)
            .SingleOrDefaultAsync(c => c.Id == id && c.CompanyId == company);
        if (cycle == null || (op == "salary" && cycle.PostedAt != null) || (op == "add" && cycle.PostedAt == null)) return null;
        if (op == "add")
        {
            if (input.Entries is not { Count: > 0 } added || added.Any(e => e == null || e.Salary <= 0)) return null;
            var ids = added.Select(e => e.EmployeeId).ToArray();
            var accounts = await db.Employees.Where(e => e.CompanyId == company && !e.IsDeleted && ids.Contains(e.Id))
                .OrderBy(e => e.Id).Select(e => new { e.Id, e.AccountNumber }).ToArrayAsync();
            if (accounts.Length != added.Count) return null;
            return new(new { fromAccount = cycle.DebitAccount, cycle.Currency, cycle.SalaryMonth,
                amount = added.Sum(e => e.Salary), count = added.Count }, new { accounts, added });
        }
        var entries = cycle.Entries.Where(e => e.Employee != null && !e.Employee.IsDeleted &&
            (op == "salary" ? string.Equals(e.Employee.AccountType, "account", StringComparison.OrdinalIgnoreCase) &&
                e.Employee.AccountNumber?.Length == 13 && !string.IsNullOrWhiteSpace(e.Employee.AccountNumber)
                : !e.IsTransferred && (input.EntryIds?.Contains(e.Id) == true || input.EmployeeIds?.Contains(e.EmployeeId) == true)))
            .OrderBy(e => e.Id).ToArray();
        if (entries.Length == 0 || entries.Any(e => e.Employee.CompanyId != company || e.IsTransferred)) return null;
        // Mobile can edit a failed amount just before reposting. At execution
        // always use persisted amounts, never client-supplied overrides.
        var amounts = entries.ToDictionary(e => e.Id, e => e.Amount);
        if (op == "repost" && input.RetryAmounts is { } changes)
        {
            if (changes.Length != entries.Length || changes.Any(c => c == null || !amounts.ContainsKey(c.EntryId)
                || c.Salary <= 0 || decimal.Round(c.Salary, 3) != c.Salary) ||
                changes.Select(c => c.EntryId).Distinct().Count() != entries.Length) return null;
            foreach (var change in changes) amounts[change.EntryId] = change.Salary;
        }
        static string Money(decimal amount) => amount.ToString("F3", System.Globalization.CultureInfo.InvariantCulture);
        var pricing = await db.Pricings.FirstOrDefaultAsync(p => p.TrxCatId == 17 && p.Unit == 1);
        if (pricing?.Price is not > 0) return null;
        return new(new { fromAccount = cycle.DebitAccount, cycle.Currency, cycle.SalaryMonth,
            commissionOnRecipient = true, count = entries.Length, amount = Money(amounts.Values.Sum()), fee = entries.Length * pricing.Price },
            new { pricing.GL1, cycle.AdditionalMonth, cycle.PostedAt, cycle.BankReference,
                items = entries.Select(e => new { e.Id, e.EmployeeId, amount = Money(amounts[e.Id]), e.Employee.AccountNumber, e.Employee.AccountType }) });
    }
}

internal static class TransactionFilters
{
    internal static RouteHandlerBuilder RequireTransaction(this RouteHandlerBuilder route, string operation) =>
        route.AddEndpointFilter((call, next) => TransactionAuthorizationEndpoints.Execute(operation, call, next));
}
