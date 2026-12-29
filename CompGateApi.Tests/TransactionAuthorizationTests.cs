using System.Net;
using System.Security.Claims;
using System.Text.Json;
using CompGateApi.Data.Context;
using CompGateApi.Data.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using static CompGateApi.Endpoints.TransactionAuthorizationEndpoints;

namespace CompGateApi.Tests;

public sealed class TransactionAuthorizationTests
{
    [Fact]
    public async Task SalaryReviewBindsSelectedEmployeesAndProposedMobileAmounts()
    {
        await using var db = new CompGateApiDbContext(new DbContextOptionsBuilder<CompGateApiDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        db.Pricings.Add(new Pricing { TrxCatId = 17, Unit = 1, Price = 5 });
        var cycle = new SalaryCycle { Id = 7, CompanyId = 9, DebitAccount = "1000000000001" };
        for (int i = 1; i <= 2; i++)
            cycle.Entries.Add(new SalaryEntry { Id = i, Amount = 100, EmployeeId = i,
                Employee = new Employee { Id = i, Name = "Test", CompanyId = 9, AccountNumber = "200000000000" + i } });
        db.SalaryCycles.Add(cycle);
        await db.SaveChangesAsync();
        var full = await Review(db, 9, "salary", new Selection(7));
        Assert.Equal(2, JsonSerializer.SerializeToElement(full!.Summary).GetProperty("count").GetInt32());
        Assert.Null(await Review(db, 8, "salary", new Selection(7)));
        cycle.PostedAt = DateTime.UtcNow;
        await db.SaveChangesAsync();
        Assert.Null(await Review(db, 9, "salary", new Selection(7)));
        var proposed = new Selection(7, [1], RetryAmounts: [new RetryAmount(1, 250)]);
        var expected = JsonSerializer.Serialize(await Review(db, 9, "repost", proposed));
        var first = cycle.Entries.First(e => e.Id == 1);
        first.Amount = 250.000m;
        await db.SaveChangesAsync();
        Assert.Equal(expected, JsonSerializer.Serialize(await Review(db, 9, "repost", new Selection(7, [1]))));
        Assert.NotEqual(expected, JsonSerializer.Serialize(await Review(db, 9, "repost", new Selection(7, [2]))));
        first.Employee.AccountNumber = "3000000000001";
        Assert.NotEqual(expected, JsonSerializer.Serialize(await Review(db, 9, "repost", new Selection(7, [1]))));
        first.IsTransferred = true;
        Assert.Null(await Review(db, 9, "repost", new Selection(7, [1])));
        Assert.NotNull(await Review(db, 9, "add", new Selection(7,
            Entries: [new SalaryEntryUpsertDto { EmployeeId = 1, Salary = 300 }])));
    }

    [Theory]
    [InlineData("onepay")]
    [InlineData("lypay")]
    public async Task ExternalReviewRequiresOwnedPendingPayment(string rail)
    {
        await using var db = new CompGateApiDbContext(new DbContextOptionsBuilder<CompGateApiDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        db.OnePayTransfers.Add(new OnePayTransfer { Id = 5, CompanyId = 4, Amount = 15 });
        db.LyPayTransfers.Add(new LyPayTransfer { Id = 5, CompanyId = 4, Amount = 20 });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var snapshot = await Review(db, 4, rail, new Selection(5));
        Assert.Equal(rail == "onepay" ? 15 : 20, JsonSerializer.SerializeToElement(snapshot!.Summary).GetProperty("Amount").GetInt32());
        Assert.Null(await Review(db, 3, rail, new Selection(5)));
        (await db.OnePayTransfers.SingleAsync()).Status = OnePayTransferStatus.Completed;
        (await db.LyPayTransfers.SingleAsync()).Status = LyPayTransferStatus.Completed;
        await db.SaveChangesAsync();
        Assert.Null(await Review(db, 4, rail, new Selection(5)));
    }

    private sealed class Auth(HttpStatusCode result) : HttpMessageHandler, IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(this, false) { BaseAddress = new Uri("https://auth.test/") };
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal("/api/auth/verify-transaction-2fa", request.RequestUri!.AbsolutePath);
            Assert.Equal("Bearer test", request.Headers.Authorization!.ToString());
            return Task.FromResult(new HttpResponseMessage(result));
        }
    }

    [Theory]
    [InlineData("success")]
    [InlineData("wrong session")]
    [InlineData("wrong user")]
    [InlineData("wrong company")]
    [InlineData("wrong operation")]
    [InlineData("changed amount")]
    [InlineData("wrong id")]
    [InlineData("expired")]
    [InlineData("missing")]
    [InlineData("invalid")]
    [InlineData("unexpected 200")]
    public async Task PostingRequiresSingleUseBoundGrant(string scenario)
    {
        await using var connection = new SqliteConnection("Data Source=:memory:;Foreign Keys=False");
        await connection.OpenAsync();
        await using var db = new CompGateApiDbContext(new DbContextOptionsBuilder<CompGateApiDbContext>()
            .UseSqlite(connection).Options);
        // Use only these two tables. SQLite needs a default for SQL Server rowversion.
        foreach (var statement in db.Database.GenerateCreateScript().Split(';'))
        {
            if (statement.TrimStart().StartsWith("CREATE TABLE \"TransferRequests\"") ||
                statement.TrimStart().StartsWith("CREATE TABLE \"Settings\"") ||
                statement.TrimStart().StartsWith("CREATE TABLE \"TransactionAuthorizations\""))
                await db.Database.ExecuteSqlRawAsync(statement.Replace("\"Version\" BLOB NOT NULL", "\"Version\" BLOB NOT NULL DEFAULT (randomblob(8))"));
        }
        var transfer = new TransferRequest { Id = 17, CompanyId = 9, CurrencyId = 3, Amount = 45, FromAccount = "A", ToAccount = "B" };
        db.Settings.Add(new Settings { Id = 1, CommissionAccountEUR = "0000000000001" });
        db.TransferRequests.Add(transfer);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        using var provider = new ServiceCollection().AddSingleton(db).BuildServiceProvider();
        var ctx = new DefaultHttpContext { RequestServices = provider };
        ctx.Items["CompanyId"] = 9;
        ctx.Items["AppUserId"] = 8;
        ctx.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sessionId", "original")]));
        ctx.Request.Headers.Authorization = "Bearer test";
        ctx.Request.RouteValues["id"] = "17";
        await Prepare(ctx, db, "internal", new Selection(17));
        var row = await db.TransactionAuthorizations.SingleAsync();
        var dto = new Verification(row.Id, "012345");
        if (scenario == "invalid")
        {
            for (var i = 0; i < 3; i++) await Verify(ctx, db, dto, new Auth(HttpStatusCode.UnprocessableEntity));
            await Verify(ctx, db, dto, new Auth(HttpStatusCode.NoContent));
            Assert.Equal("Failed", row.Status);
            Assert.Null(row.GrantHash);
            return;
        }
        if (scenario == "unexpected 200")
        {
            await Verify(ctx, db, dto, new Auth(HttpStatusCode.OK));
            Assert.Null(row.GrantHash);
            return;
        }
        var verified = await Verify(ctx, db, dto, new Auth(HttpStatusCode.NoContent));
        var grant = JsonSerializer.SerializeToElement(((IValueHttpResult)verified).Value).GetProperty("grant").GetString();
        Assert.NotEqual(row.GrantHash, grant);
        if (scenario != "missing") ctx.Request.Headers["X-Transaction-Authorization"] = grant;
        if (scenario == "expired") row.ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1);
        if (scenario == "wrong user") ctx.Items["AppUserId"] = 42;
        if (scenario == "wrong company") ctx.Items["CompanyId"] = 42;
        if (scenario == "wrong session") ctx.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sessionId", "other")]));
        if (scenario == "wrong id") ctx.Request.RouteValues["id"] = "16";
        if (scenario == "changed amount") (await db.TransferRequests.SingleAsync()).Amount++;
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        int payments = 0;
        var invocation = new DefaultEndpointFilterInvocationContext(ctx);
        ValueTask<object?> Pay(EndpointFilterInvocationContext _) => ValueTask.FromResult<object?>(++payments);
        var op = scenario == "wrong operation" ? "onepay" : "internal";
        var first = await Execute(op, invocation, Pay);
        if (scenario == "success") Assert.True(payments == 1, JsonSerializer.Serialize(first));
        await Execute(op, invocation, Pay);
        Assert.Equal(scenario == "success" ? 1 : 0, payments);
    }
}
