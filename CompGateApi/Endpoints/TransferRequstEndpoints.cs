using CompGateApi.Core.Startup;
using System.Security.Claims;
using System.Text.Json;
using AutoMapper;
using CompGateApi.Abstractions;
using CompGateApi.Core.Abstractions;
using CompGateApi.Core.Dtos;
using CompGateApi.Core.Notifications;
using CompGateApi.Data.Context;
using CompGateApi.Data.Models;
using FluentValidation;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace CompGateApi.Endpoints
{
    public class TransferRequestEndpoints : IEndpoints
    {
        public void RegisterEndpoints(WebApplication app)
        {
            var transfers = app
                .MapGroup("/api/transfers")
                .RequireAuthorization("RequireCompanyUser")
                .WithTags("Transfers");

            transfers.MapGet("/", GetMyTransfers)
                     .Produces<PagedResult<TransferRequestDto>>(200);

            transfers.MapGet("/{id:int}", GetMyTransferById)
                     .Produces<TransferRequestDto>(200)
                     .Produces(404);

            transfers.MapPost("/", CreateTransfer)
                .WithMetadata(new FinancialPermission("canCreateTransfer")).RequireAuthorization("FinancialPermission")
                     .Accepts<TransferRequestCreateDto>("application/json")
                     .Produces<TransferRequestDto>(201)
                     .Produces(400)
                     .Produces(401);

            transfers.MapPost("/{id:int}/post", ExecuteTransfer).RequireTransaction("internal")
                .WithMetadata(new FinancialPermission("canPostTransfer")).RequireAuthorization("FinancialPermission")
                     .Produces(200)
                     .Produces(400)
                     .Produces(401)
                     .Produces(404);

            transfers.MapGet("/accounts", LookupAccounts)
                     .WithName("LookupAccounts")
                     .Produces<List<AccountDto>>(200)
                     .Produces(400)
                     .Produces(404);

            transfers.MapGet("/statement", GetStatement)
                     .Produces<List<StatementEntryDto>>(200)
                     .Produces(400);

            var admin = app.MapGroup("/api/admin/transfers")
                           .RequireAuthorization("RequireAdminUser")
                           .WithTags("Transfers");

            admin.MapGet("/", GetAllAdmin)
                 .Produces<PagedResult<TransferRequestDto>>(200);

            admin.MapPut("/{id:int}/status", UpdateStatus)
                 .Accepts<TransferRequestStatusUpdateDto>("application/json")
                 .Produces<TransferRequestDto>(200)
                 .Produces(400)
                 .Produces(404);
            // POST alias for status update
            admin.MapPost("/{id:int}/status/update", UpdateStatus)
                 .Accepts<TransferRequestStatusUpdateDto>("application/json")
                 .Produces<TransferRequestDto>(200)
                 .Produces(400)
                 .Produces(404);

            admin.MapGet("/{id:int}", GetAdminTransferById)
                 .Produces<TransferRequestDto>(200)
                 .Produces(404);
        }

        // ── Helpers ────────────────────────────────────────────────────────────

        static bool TryGetAuthUserId(HttpContext ctx, out int userId)
        {
            var raw = ctx.User.FindFirstValue(ClaimTypes.NameIdentifier)
                   ?? ctx.User.FindFirstValue("nameid")
                   ?? ctx.User.FindFirstValue("sub"); // ⬅️ Add this line
            return int.TryParse(raw, out userId);
        }

        // ── “My” transfers ──────────────────────────────────────────────────────

        public static async Task<IResult> GetMyTransfers(
            HttpContext ctx,
            ITransferRequestRepository repo,
            IMapper mapper,
            IUserRepository userRepo,
            [FromQuery] int page = 1,
            [FromQuery] int limit = 50,
            [FromQuery] string? searchTerm = null)
        {
            if (!TryGetAuthUserId(ctx, out var authId))
                return Results.Unauthorized();

            var me = await userRepo.GetUserByAuthId(
                authId,
                ctx.Request.Headers["Authorization"].FirstOrDefault() ?? string.Empty);
            if (me == null || !me.CompanyId.HasValue)
                return Results.Unauthorized();

            var total = await repo.GetCountByCompanyAsync(me.CompanyId.Value, searchTerm);
            var list = await repo.GetAllByCompanyAsync(me.CompanyId.Value, searchTerm, page, limit);
            var dtos = list.Select(r => mapper.Map<TransferRequestDto>(r)).ToList();
            var toCompanyNames = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);

            foreach (var toAccount in list
                .Select(t => t.ToAccount?.Trim())
                .Where(a => !string.IsNullOrWhiteSpace(a) && (a.Length == 6 || a.Length == 13))
                .Distinct(StringComparer.OrdinalIgnoreCase))
            {
                try
                {
                    var accounts = await repo.GetAccountsAsync(toAccount!);
                    toCompanyNames[toAccount!] = accounts
                        .FirstOrDefault(a => string.Equals(a.AccountString, toAccount, StringComparison.OrdinalIgnoreCase))
                        ?.CompanyName;
                }
                catch
                {
                    toCompanyNames[toAccount!] = null;
                }
            }

            foreach (var dto in dtos)
            {
                var toAccount = dto.ToAccount?.Trim();
                if (!string.IsNullOrWhiteSpace(toAccount) &&
                    toCompanyNames.TryGetValue(toAccount, out var companyName))
                {
                    dto.ToCompanyName = companyName;
                }
            }

            return Results.Ok(new PagedResult<TransferRequestDto>
            {
                Data = dtos,
                Page = page,
                Limit = limit,
                TotalRecords = total,
                TotalPages = (int)Math.Ceiling(total / (double)limit)
            });
        }

        public static async Task<IResult> GetMyTransferById(
            int id,
            HttpContext ctx,
            ITransferRequestRepository repo,
            IUserRepository userRepo,
            IMapper mapper)
        {
            if (!TryGetAuthUserId(ctx, out var authId))
                return Results.Unauthorized();

            var token = ctx.Request.Headers["Authorization"].FirstOrDefault() ?? "";
            var me = await userRepo.GetUserByAuthId(authId, token);
            if (me == null || !me.CompanyId.HasValue)
                return Results.Unauthorized();

            var ent = await repo.GetByIdAsync(id);
            if (ent == null || ent.CompanyId != me.CompanyId.Value)
                return Results.NotFound();

            return Results.Ok(mapper.Map<TransferRequestDto>(ent));
        }

        // ── Admin single view ───────────────────────────────────────────────────

        public static async Task<IResult> GetAdminTransferById(
            int id,
            HttpContext ctx,
            ITransferRequestRepository repo,
            IUserRepository userRepo,
            IMapper mapper)
        {
            if (!TryGetAuthUserId(ctx, out _))
                return Results.Unauthorized();

            var ent = await repo.GetByIdAsync(id);
            if (ent == null) return Results.NotFound();

            return Results.Ok(mapper.Map<TransferRequestDto>(ent));
        }

        // ── Create a new transfer ───────────────────────────────────────────────

        public static async Task<IResult> CreateTransfer(
         HttpContext ctx,
         [FromBody] TransferRequestCreateDto dto,
         [FromServices] ITransferRequestRepository repo,
         [FromServices] IUserRepository userRepo,
         [FromServices] IValidator<TransferRequestCreateDto> validator,
         [FromServices] IMapper mapper,
         [FromServices] ILogger<TransferRequestEndpoints> log,
         [FromServices] IHttpClientFactory httpFactory,           // kept to preserve signature (unused here)
         [FromServices] CompGateApiDbContext db,
         [FromServices] INotificationEventWriter notificationWriter)
        {
            // 1) Validate input
            var v = await validator.ValidateAsync(dto);
            if (!v.IsValid)
                return Results.BadRequest(v.Errors.Select(e => e.ErrorMessage));

            // 2) Auth context
            var rawAuthId =
                ctx.User.FindFirstValue(ClaimTypes.NameIdentifier) ??
                ctx.User.FindFirstValue("nameid") ??
                ctx.User.FindFirstValue("sub");

            if (!int.TryParse(rawAuthId, out var authId))
                return Results.Unauthorized();

            var bearer = ctx.Request.Headers["Authorization"].FirstOrDefault() ?? "";
            var me = await userRepo.GetUserByAuthId(authId, bearer);
            if (me is null || !me.CompanyId.HasValue || me.ServicePackageId <= 0)
                return Results.Unauthorized();

            // 3) Resolve currency from incoming code (CurrencyDesc)
            var code = dto.CurrencyDesc?.Trim().ToUpperInvariant();
            if (string.IsNullOrWhiteSpace(code))
                return Results.BadRequest("CurrencyDesc is required.");

            var currency = await db.Currencies
                .AsNoTracking()
                .FirstOrDefaultAsync(c => ((c.Code ?? string.Empty).Trim().ToUpper()) == code);
            if (currency is null)
            {
                var available = await db.Currencies.AsNoTracking()
                                   .Select(c => c.Code)
                                   .ToListAsync();
                return Results.BadRequest($"Unknown currency code '{dto.CurrencyDesc}'. Available: {string.Join(", ", available)}");
            }

            dto.CurrencyId = currency.Id;

            // 4) Create draft transfer only (no posting to core bank yet)
            await using var transaction = await db.Database.BeginTransactionAsync(ctx.RequestAborted);
            var result = await repo.CreateDraftAsync(
                userId: me.UserId,
                companyId: me.CompanyId.Value,
                servicePackageId: me.ServicePackageId,
                dto: dto,
                bearer: bearer,
                ct: ctx.RequestAborted);

            if (!result.Success)
                return Results.BadRequest(result.Error);

            await notificationWriter.CreateForCompanyApproversAsync(
                me.CompanyId.Value,
                me.UserId,
                "transfer_pending_approval",
                "transfer",
                result.Entity!.Id.ToString(),
                "Transfer awaiting approval",
                $"A transfer of {await NotificationMessageText.TransferDetailsAsync(result.Entity, db, repo, log, ctx.RequestAborted)} is awaiting your approval.",
                $"transfer:{result.Entity.Id}:pending",
                ctx.RequestAborted);
            await transaction.CommitAsync(ctx.RequestAborted);

            ctx.Items["TransactionId"] = result.Entity!.Id;
            var dtoResult = mapper.Map<TransferRequestDto>(result.Entity!);

            return Results.Ok(new
            {
                message = "Transfer created and saved (pending).",
                transfer = dtoResult,
                totalTakenFromSender = result.SenderTotal,
                totalReceivedByRecipient = result.ReceiverTotal,
                commission = result.Commission.ToString("0.000"),
                limits = new
                {
                    globalLimit = result.GlobalLimit,
                    dailyLimit = result.DailyLimit,
                    usedToday = result.UsedToday.ToString("0.000"),
                    monthlyLimit = result.MonthlyLimit,
                    usedThisMonth = result.UsedThisMonth.ToString("0.000")
                }
            });
        }

        // ── Lookups ─────────────────────────────────────────────────────────────

        public static async Task<IResult> LookupAccounts(
            [FromQuery] string account,
            ITransferRequestRepository repo)
        {
            if (account.Length != 6 && account.Length != 13)
                return Results.BadRequest("Account must be 13 digit.");

            var all = await repo.GetAccountsAsync(account);
            if (account.Length == 6)
                return Results.Ok(all);

            var match = all.Where(a => a.AccountString == account).ToList();
            return match.Count == 0
                ? Results.NotFound($"Account {account} not found.")
                : Results.Ok(match);
        }

        public static async Task<IResult> GetStatement(
            [FromQuery] string account,
            [FromQuery] DateTime fromDate,
            [FromQuery] DateTime toDate,
            ITransferRequestRepository repo)
        {
            if (fromDate > toDate)
                return Results.BadRequest("FromDate must precede ToDate.");

            var stm = await repo.GetStatementAsync(account, fromDate, toDate);
            return Results.Ok(stm);
        }

        // ── Admin list & status ────────────────────────────────────────────────

        public static async Task<IResult> GetAllAdmin(
            ITransferRequestRepository repo,
            IMapper mapper,
            [FromQuery] int page = 1,
            [FromQuery] int limit = 50,
            [FromQuery] string? searchTerm = null)
        {
            var total = await repo.GetCountAsync(searchTerm);
            var list = await repo.GetAllAsync(searchTerm, page, limit);
            var dtos = list.Select(r => mapper.Map<TransferRequestDto>(r)).ToList();

            return Results.Ok(new PagedResult<TransferRequestDto>
            {
                Data = dtos,
                Page = page,
                Limit = limit,
                TotalRecords = total,
                TotalPages = (int)Math.Ceiling(total / (double)limit)
            });
        }

        public static async Task<IResult> UpdateStatus(
            int id,
            [FromBody] TransferRequestStatusUpdateDto dto,
            HttpContext ctx,
            ITransferRequestRepository repo,
            IValidator<TransferRequestStatusUpdateDto> validator,
            IMapper mapper,
            ILogger<TransferRequestEndpoints> log,
            CompGateApiDbContext db,
            INotificationEventWriter notificationWriter)
        {
            var v = await validator.ValidateAsync(dto);
            if (!v.IsValid)
                return Results.BadRequest(v.Errors.Select(e => e.ErrorMessage));

            var ent = await repo.GetByIdAsync(id);
            if (ent == null) return Results.NotFound("Not found.");

            var actorAuthId = TryGetAuthUserId(ctx, out var parsedAuthId) ? parsedAuthId : 0;
            var actorUserId = await db.Users
                .Where(user => user.AuthUserId == actorAuthId)
                .Select(user => (int?)user.Id)
                .FirstOrDefaultAsync(ctx.RequestAborted);
            await using var transaction = await db.Database.BeginTransactionAsync(ctx.RequestAborted);
            ent.Status = dto.Status;
            await repo.UpdateAsync(ent);
            await notificationWriter.CreateForUserAsync(
                ent.UserId,
                actorUserId,
                "transfer_status_changed",
                "transfer",
                ent.Id.ToString(),
                "Transfer status updated",
                $"Your transfer of {await NotificationMessageText.TransferDetailsAsync(ent, db, repo, log, ctx.RequestAborted)} is now {dto.Status.Trim()}.",
                $"transfer:{ent.Id}:status:{dto.Status.Trim().ToLowerInvariant()}",
                ctx.RequestAborted);
            await transaction.CommitAsync(ctx.RequestAborted);
            return Results.Ok(mapper.Map<TransferRequestDto>(ent));
        }

        // Step 2: post a saved transfer to core bank by ID
        public static async Task<IResult> ExecuteTransfer(
            int id,
            HttpContext ctx,
            ITransferRequestRepository repo,
            IUserRepository userRepo,
            IMapper mapper,
            INotificationEventWriter notificationWriter,
            CompGateApiDbContext db,
            ILogger<TransferRequestEndpoints> log)
        {
            if (!TryGetAuthUserId(ctx, out var authId))
                return Results.Unauthorized();

            var token = ctx.Request.Headers["Authorization"].FirstOrDefault() ?? string.Empty;
            var me = await userRepo.GetUserByAuthId(authId, token);
            if (me == null || !me.CompanyId.HasValue)
                return Results.Unauthorized();

            var ent = await repo.GetByIdAsync(id);
            if (ent == null || ent.CompanyId != me.CompanyId.Value)
                return Results.NotFound();

            var exec = await repo.ExecuteAsync(id, me.UserId, me.CompanyId.Value, token, ctx.RequestAborted);
            ctx.Items["TransactionId"] = id;
            ctx.Items["BankReference"] = exec.Entity?.BankReference;
            if (!exec.Success)
                return Results.BadRequest(exec.Error);

            try
            {
                await notificationWriter.CreateForUserAsync(
                    ent.UserId,
                    me.UserId,
                    "transfer_approved",
                    "transfer",
                    ent.Id.ToString(),
                    "Transfer approved",
                    $"Your transfer of {await NotificationMessageText.TransferDetailsAsync(exec.Entity ?? ent, db, repo, log, ctx.RequestAborted)} was approved and submitted successfully.",
                    $"transfer:{ent.Id}:approved",
                    ctx.RequestAborted);
            }
            catch (Exception exception)
            {
                // The bank operation already succeeded. Preserve that result and let
                // operational monitoring surface the missing notification event.
                log.LogError(
                    exception,
                    "Failed to enqueue the approval notification for transfer {TransferId}.",
                    ent.Id);
            }

            var dto = mapper.Map<TransferRequestDto>(exec.Entity!);
            return Results.Ok(new
            {
                message = "Transfer posted successfully",
                transfer = dto,
                totalTakenFromSender = exec.SenderTotal,
                totalReceivedByRecipient = exec.ReceiverTotal
            });
        }
    }
}



