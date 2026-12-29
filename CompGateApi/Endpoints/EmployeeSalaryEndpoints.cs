using CompGateApi.Core.Startup;
// CompGateApi.Endpoints/EmployeeSalaryEndpoints.cs
using System.Security.Claims;
using CompGateApi.Abstractions;
using CompGateApi.Core.Abstractions;
using CompGateApi.Core.Dtos;
using CompGateApi.Core.Errors;
using CompGateApi.Core.Notifications;
using CompGateApi.Data.Context;
using CompGateApi.Data.Models;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace CompGateApi.Endpoints
{
    public class EmployeeSalaryEndpoints : IEndpoints
    {
        public void RegisterEndpoints(WebApplication app)
        {
            var group = app.MapGroup("/api/employees")
                .WithTags("Employees & Salaries")
                .RequireAuthorization("RequireCompanyUser");

            group.MapGet("/", GetAllEmployees);
            group.MapPost("/", CreateEmployee);
            group.MapPost("/upload", ImportEmployeesFromExcel)
                .Accepts<IFormFile>("multipart/form-data")
                .Produces<EmployeeExcelImportResultDto>(StatusCodes.Status200OK)
                .Produces(StatusCodes.Status400BadRequest);
            group.MapPut("/{id:int}", UpdateEmployee);
            group.MapPost("/{id:int}/update", UpdateEmployee); // POST alias
            group.MapDelete("/{id:int}", DeleteEmployee);
            group.MapPost("/{id:int}/delete", DeleteEmployee); // POST alias
            group.MapPut("/batch", BatchUpdateEmployees);
            group.MapPost("/batch/update", BatchUpdateEmployees); // POST alias
            group.MapGet("/{id:int}", GetEmployeeById);                         // <-- NEW
            group.MapGet("/salarycycles/{id:int}", GetSalaryCycleById);         // <-- NEW
            group.MapGet("/salarycycles/{cycleId:int}/entries/{entryId:int}",   // <-- NEW
                         GetSalaryEntryById);

            group.MapGet("/salarycycles", GetSalaryCycles);
            group.MapPost("/salarycycles", CreateSalaryCycle)
                .WithMetadata(new FinancialPermission("canCreateOrEditSalaryCycle")).RequireAuthorization("FinancialPermission");
            group.MapDelete("/salarycycles/{id:int}", DeleteDraftSalaryCycle);
            group.MapPost("/salarycycles/{id:int}/post", PostSalaryCycle).RequireTransaction("salary")
                .WithMetadata(new FinancialPermission("canPostSalaryCycle")).RequireAuthorization("FinancialPermission");
            group.MapPost("/salarycycles/{id:int}/repost", RepostFailedEntries).RequireTransaction("repost")
                .WithMetadata(new FinancialPermission("canPostSalaryCycle")).RequireAuthorization("FinancialPermission");
            group.MapGet("/salarycycles/{id:int}/entries/failed", GetFailedEntries);
            group.MapPost("/salarycycles/{cycleId:int}/entries/{entryId:int}/edit", EditEntryAndEmployee)
                .WithMetadata(new FinancialPermission("canCreateOrEditSalaryCycle")).RequireAuthorization("FinancialPermission");
            group.MapPost("/salarycycles/{id:int}/entries/add", AddEntriesToPostedSalaryCycle).RequireTransaction("add")
                .WithMetadata(new FinancialPermission("canPostSalaryCycle")).RequireAuthorization("FinancialPermission");
            // in RegisterEndpoints
            group.MapPut("/salarycycles/{id:int}", SaveSalaryCycle)
                .WithMetadata(new FinancialPermission("canCreateOrEditSalaryCycle")).RequireAuthorization("FinancialPermission");
            group.MapPost("/salarycycles/{id:int}/update", SaveSalaryCycle)
                .WithMetadata(new FinancialPermission("canCreateOrEditSalaryCycle")).RequireAuthorization("FinancialPermission"); // POST alias


            var admin = app.MapGroup("/api/admin/salarycycles")
                        .WithTags("Employees & Salaries (Admin)")
                        .RequireAuthorization("RequireAdminUser");

            admin.MapGet("/", AdminGetSalaryCycles)
                 .Produces<PagedResult<SalaryCycleAdminListItemDto>>(200);

            admin.MapGet("/{id:int}", AdminGetSalaryCycleById)
                 .Produces<SalaryCycleAdminDetailDto>(200)
                 .Produces(404);
        }

        private static int GetAuthUserId(HttpContext ctx)
        {
            var raw = ctx.User.FindFirst("nameid")?.Value
                   ?? ctx.User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
            if (int.TryParse(raw, out var id)) return id;
            throw new UnauthorizedAccessException("Missing/invalid 'nameid' claim.");
        }

        public static async Task<IResult> GetAllEmployees(
            HttpContext ctx,
            [FromServices] IEmployeeSalaryRepository repo,
            [FromServices] CompGateApiDbContext db,
            [FromQuery] string? searchTerm,
            [FromQuery] int page = 1,
            [FromQuery] int limit = 50)
        {
            if (page < 1 || limit is < 1 or > 100)
            {
                return Results.BadRequest(new
                {
                    error = "Page must be positive and limit must be between 1 and 100."
                });
            }

            var authId = GetAuthUserId(ctx);
            var companyId = await db.Users
                .AsNoTracking()
                .Where(user => user.AuthUserId == authId)
                .Select(user => user.CompanyId)
                .FirstOrDefaultAsync(ctx.RequestAborted);
            if (companyId == null) return Results.Unauthorized();

            var employees = await repo.GetAllEmployeesAsync(
                companyId.Value,
                searchTerm,
                page,
                limit);
            return Results.Ok(employees);
        }

        public static async Task<IResult> CreateEmployee(
            [FromBody] EmployeeCreateDto dto,
            HttpContext ctx,
            [FromServices] IEmployeeSalaryRepository repo,
            [FromServices] IUserRepository userRepo)
        {
            var authId = GetAuthUserId(ctx);
            var bearer = ctx.Request.Headers["Authorization"].FirstOrDefault() ?? "";
            var user = await userRepo.GetUserByAuthId(authId, bearer);
            if (user?.CompanyId == null) return Results.Unauthorized();

            try
            {
                var employee = await repo.CreateEmployeeAsync(user.CompanyId.Value, dto);
                return Results.Ok(employee);
            }
            catch (EmployeeAccountConflictException ex)
            {
                return Results.Conflict(new { code = "employee_account_conflict", message = ex.Message });
            }
            catch (InvalidDataException ex)
            {
                return Results.BadRequest(new { message = ex.Message });
            }
        }

        public static async Task<IResult> ImportEmployeesFromExcel(
            HttpRequest request,
            HttpContext ctx,
            [FromServices] IEmployeeSalaryRepository repo,
            [FromServices] ILogger<EmployeeSalaryEndpoints> log,
            [FromServices] CompGateApiDbContext db)
        {
            var authId = GetAuthUserId(ctx);
            // An employee import only needs the authenticated user's company.
            // Do not make its availability depend on AuthApi or BankApi calls.
            var companyId = await db.Users.AsNoTracking()
                .Where(user => user.AuthUserId == authId)
                .Select(user => user.CompanyId)
                .FirstOrDefaultAsync(ctx.RequestAborted);
            if (companyId == null) return Results.Unauthorized();

            try
            {
                if (!request.HasFormContentType)
                    return Results.BadRequest(new { error = "Request must be multipart/form-data." });

                var form = await request.ReadFormAsync();
                var file = form.Files.GetFile("files") ?? form.Files.FirstOrDefault();

                if (file == null || file.Length == 0)
                    return Results.BadRequest(new { error = "Please upload a non-empty .xlsx file." });

                var extension = Path.GetExtension(file.FileName);
                if (!string.Equals(extension, ".xlsx", StringComparison.OrdinalIgnoreCase))
                    return Results.BadRequest(new { error = "Only .xlsx files are supported." });

                await using var stream = file.OpenReadStream();
                var result = await repo.ImportEmployeesFromExcelAsync(companyId.Value, stream);
                return Results.Ok(result);
            }
            catch (EmployeeAccountConflictException ex)
            {
                return Results.Conflict(new { code = "employee_account_conflict", message = ex.Message });
            }
            catch (InvalidDataException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
            catch (Exception ex)
            {
                log.LogError(ex, "Unhandled error while importing employee excel for company {CompanyId}", companyId.Value);
                return Results.Json(new
                {
                    message = "The employee Excel import could not be completed. Contact support with the reference below.",
                    reference = ctx.TraceIdentifier
                }, statusCode: StatusCodes.Status500InternalServerError);
            }
        }

        public static async Task<IResult> UpdateEmployee(
            int id,
            [FromBody] EmployeeCreateDto dto,
            HttpContext ctx,
            [FromServices] IEmployeeSalaryRepository repo,
            [FromServices] IUserRepository userRepo)
        {
            var authId = GetAuthUserId(ctx);
            var bearer = ctx.Request.Headers["Authorization"].FirstOrDefault() ?? "";
            var user = await userRepo.GetUserByAuthId(authId, bearer);
            if (user?.CompanyId == null) return Results.Unauthorized();

            try
            {
                var updated = await repo.UpdateEmployeeAsync(user.CompanyId.Value, id, dto);
                return updated == null ? Results.NotFound() : Results.Ok(updated);
            }
            catch (EmployeeAccountConflictException ex)
            {
                return Results.Conflict(new { code = "employee_account_conflict", message = ex.Message });
            }
            catch (InvalidDataException ex)
            {
                return Results.BadRequest(new { message = ex.Message });
            }
        }

        public static async Task<IResult> DeleteEmployee(
            int id,
            HttpContext ctx,
            [FromServices] IEmployeeSalaryRepository repo,
            [FromServices] IUserRepository userRepo)
        {
            var authId = GetAuthUserId(ctx);
            var bearer = ctx.Request.Headers["Authorization"].FirstOrDefault() ?? "";
            var user = await userRepo.GetUserByAuthId(authId, bearer);
            if (user?.CompanyId == null) return Results.Unauthorized();

            var result = await repo.DeleteEmployeeAsync(user.CompanyId.Value, id);
            return result ? Results.NoContent() : Results.NotFound();
        }

        public static async Task<IResult> BatchUpdateEmployees(
            [FromBody] List<EmployeeDto> updates,
            HttpContext ctx,
            [FromServices] IEmployeeSalaryRepository repo,
            [FromServices] IUserRepository userRepo)
        {
            var authId = GetAuthUserId(ctx);
            var bearer = ctx.Request.Headers["Authorization"].FirstOrDefault() ?? "";
            var user = await userRepo.GetUserByAuthId(authId, bearer);
            if (user?.CompanyId == null) return Results.Unauthorized();

            var success = await repo.BatchUpdateAsync(user.CompanyId.Value, updates);
            return success ? Results.Ok("Batch updated successfully.") : Results.BadRequest("Failed to update batch.");
        }


        public static async Task<IResult> GetEmployeeById(
    int id,
    HttpContext ctx,
    IEmployeeSalaryRepository repo,
    IUserRepository userRepo)
        {
            var authId = GetAuthUserId(ctx);
            var bearer = ctx.Request.Headers["Authorization"].FirstOrDefault() ?? "";
            var user = await userRepo.GetUserByAuthId(authId, bearer);
            if (user?.CompanyId == null) return Results.Unauthorized();

            var dto = await repo.GetEmployeeAsync(user.CompanyId.Value, id);
            return dto == null ? Results.NotFound() : Results.Ok(dto);
        }

        public static async Task<IResult> GetSalaryCycleById(
            int id,
            HttpContext ctx,
            IEmployeeSalaryRepository repo,
            IUserRepository userRepo)
        {
            var authId = GetAuthUserId(ctx);
            var bearer = ctx.Request.Headers["Authorization"].FirstOrDefault() ?? "";
            var user = await userRepo.GetUserByAuthId(authId, bearer);
            if (user?.CompanyId == null) return Results.Unauthorized();

            var dto = await repo.GetSalaryCycleAsync(user.CompanyId.Value, id);
            return dto == null ? Results.NotFound() : Results.Ok(dto);
        }

        public static async Task<IResult> GetSalaryEntryById(
            int cycleId,
            int entryId,
            HttpContext ctx,
            IEmployeeSalaryRepository repo,
            IUserRepository userRepo)
        {
            var authId = GetAuthUserId(ctx);
            var bearer = ctx.Request.Headers["Authorization"].FirstOrDefault() ?? "";
            var user = await userRepo.GetUserByAuthId(authId, bearer);
            if (user?.CompanyId == null) return Results.Unauthorized();

            var dto = await repo.GetSalaryEntryAsync(user.CompanyId.Value, cycleId, entryId);
            return dto == null ? Results.NotFound() : Results.Ok(dto);
        }

        public static async Task<IResult> GetSalaryCycles(
            HttpContext ctx,
            [FromServices] IEmployeeSalaryRepository repo,
            [FromServices] IUserRepository userRepo,
            [FromQuery] int page = 1,
            [FromQuery] int limit = 50)
        {
            var authId = GetAuthUserId(ctx);
            var bearer = ctx.Request.Headers["Authorization"].FirstOrDefault() ?? "";
            var user = await userRepo.GetUserByAuthId(authId, bearer);
            if (user?.CompanyId == null) return Results.Unauthorized();

            var cycles = await repo.GetSalaryCyclesAsync(user.CompanyId.Value, page, limit);
            return Results.Ok(cycles);
        }

        public static async Task<IResult> CreateSalaryCycle(
            [FromBody] SalaryCycleCreateDto dto,
            HttpContext ctx,
            [FromServices] IEmployeeSalaryRepository repo,
            [FromServices] IUserRepository userRepo,
            [FromServices] ILogger<EmployeeSalaryEndpoints> log,
            [FromServices] CompGateApiDbContext db,
            [FromServices] INotificationEventWriter notificationWriter)
        {
            try
            {
                var authId = GetAuthUserId(ctx);
                var bearer = ctx.Request.Headers["Authorization"].FirstOrDefault() ?? "";
                var user = await userRepo.GetUserByAuthId(authId, bearer);

                if (user?.CompanyId == null)
                    return Results.Unauthorized();

                await using var transaction = await db.Database.BeginTransactionAsync(ctx.RequestAborted);
                var cycle = await repo.CreateSalaryCycleAsync(
                                user.CompanyId.Value,
                                user.UserId,
                                dto);

                await notificationWriter.CreateForCompanyApproversAsync(
                    user.CompanyId.Value,
                    user.UserId,
                    "salary_pending_approval",
                    "salary",
                    cycle.Id.ToString(),
                    "Salary cycle awaiting approval",
                    $"Salaries for {NotificationMessageText.SalaryPeriod(cycle.SalaryMonth, cycle.AdditionalMonth)} are awaiting your approval.",
                    $"salary:{cycle.Id}:pending",
                    ctx.RequestAborted);
                await transaction.CommitAsync(ctx.RequestAborted);

                return Results.Ok(cycle);
            }
            /* -- domain / validation errors we want to surface to caller -- */
            catch (InvalidOperationException ex)
            {
                log.LogWarning(ex, "CreateSalaryCycle business-rule failure");
                return Results.BadRequest(new { error = ex.Message });
            }
            /* -- anything else is still a 500, but now **logged** -- */
            catch (Exception ex)
            {
                log.LogError(ex, "Unhandled error in CreateSalaryCycle");
                return Results.StatusCode(StatusCodes.Status500InternalServerError);
            }
        }

        public static async Task<IResult> DeleteDraftSalaryCycle(
            int id,
            HttpContext ctx,
            [FromServices] IEmployeeSalaryRepository repo,
            [FromServices] IUserRepository userRepo)
        {
            var authId = GetAuthUserId(ctx);
            var bearer = ctx.Request.Headers["Authorization"].FirstOrDefault() ?? "";
            var user = await userRepo.GetUserByAuthId(authId, bearer);
            if (user?.CompanyId == null) return Results.Unauthorized();
            if (!user.IsCompanyAdmin &&
                !user.Permissions.Contains(
                    "canCreateOrEditSalaryCycle",
                    StringComparer.OrdinalIgnoreCase))
                return Results.Forbid();

            var existing = await repo.GetSalaryCycleAsync(user.CompanyId.Value, id);
            if (existing is null)
                return Results.NotFound(new { error = "Salary cycle not found for this company.", cycleId = id });
            if (existing.PostedAt is not null)
                return Results.Conflict(new { error = "A posted salary cycle cannot be deleted.", cycleId = id });
            if (existing.Entries.Any(entry =>
                    entry.IsTransferred ||
                    !string.IsNullOrWhiteSpace(entry.TransferResultCode) ||
                    !string.IsNullOrWhiteSpace(entry.TransferResultReason)))
                return Results.Conflict(new { error = "A salary cycle with posting results cannot be deleted.", cycleId = id });

            var deleted = await repo.DeleteDraftSalaryCycleAsync(user.CompanyId.Value, id);
            return deleted
                ? Results.Ok(new { cycleId = id, deleted = true })
                : Results.Conflict(new { error = "The salary cycle changed before it could be deleted.", cycleId = id });
        }

        public static async Task<IResult> PostSalaryCycle(
    int id,
    HttpContext ctx,
    [FromServices] IEmployeeSalaryRepository repo,
    [FromServices] IUserRepository userRepo,
    ILogger<EmployeeSalaryEndpoints> log,
    [FromServices] INotificationEventWriter notificationWriter)
        {
            var authId = GetAuthUserId(ctx);
            var bearer = ctx.Request.Headers["Authorization"].FirstOrDefault() ?? "";
            var user = await userRepo.GetUserByAuthId(authId, bearer);
            if (user?.CompanyId == null) return Results.Unauthorized();

            try
            {
                var result = await repo.PostSalaryCycleAsync(user.CompanyId.Value, id, user.UserId);
                if (result is null) return Results.NotFound();

                try
                {
                    await notificationWriter.CreateForUserAsync(
                        result.CreatedByUserId,
                        user.UserId,
                        "salary_cycle_approved",
                        "salary",
                        id.ToString(),
                        "Salary cycle approved",
                        $"Your salary cycle for {NotificationMessageText.SalaryPeriod(result.SalaryMonth, result.AdditionalMonth)} was approved and submitted successfully.",
                        $"salary:{id}:approved",
                        ctx.RequestAborted);
                }
                catch (Exception exception)
                {
                    // Salary posting is an external financial operation and has already
                    // succeeded; a push-enqueue failure must not change that outcome.
                    log.LogError(
                        exception,
                        "Failed to enqueue the approval notification for salary cycle {CycleId}.",
                        id);
                }

                // shape: include your cycle and the bank’s per-entry outcome
                return Results.Ok(new
                {
                    cycle = result,
                });
            }
            catch (PayrollException ex)
            {
                log.LogWarning(ex, "PostSalaryCycle business-rule failure");
                // Include cycle with per-entry reasons so caller sees what failed
                try
                {
                    var authId2 = GetAuthUserId(ctx);
                    var token2 = ctx.Request.Headers["Authorization"].FirstOrDefault() ?? "";
                    var user2 = await userRepo.GetUserByAuthId(authId2, token2);
                    var cycleDto = user2?.CompanyId != null ? await repo.GetSalaryCycleAsync(user2.CompanyId.Value, id) : null;
                    return Results.BadRequest(new { error = ex.Message, cycle = cycleDto });
                }
                catch
                {
                    return Results.BadRequest(new { error = ex.Message });
                }
            }
            catch (Exception ex)
            {
                log.LogError(ex, "Unhandled error in PostSalaryCycle");
                return Results.StatusCode(500);
            }
        }

        public static async Task<IResult> RepostFailedEntries(
            int id,
            [FromBody] SalaryRepostIdsRequestDto dto,
            HttpContext ctx,
            [FromServices] IEmployeeSalaryRepository repo,
            [FromServices] IUserRepository userRepo,
            ILogger<EmployeeSalaryEndpoints> log)
        {
            var authId = GetAuthUserId(ctx);
            var bearer = ctx.Request.Headers["Authorization"].FirstOrDefault() ?? "";
            var user = await userRepo.GetUserByAuthId(authId, bearer);
            if (user?.CompanyId == null) return Results.Unauthorized();

            try
            {
                var result = await repo.RepostFailedEntriesAsync(user.CompanyId.Value, id, user.UserId, dto);
                if (result is null) return Results.NotFound();
                return Results.Ok(result);
            }
            catch (PayrollException ex)
            {
                log.LogWarning(ex, "RepostFailedEntries business-rule failure");
                return Results.BadRequest(new { error = ex.Message });
            }
            catch (Exception ex)
            {
                log.LogError(ex, "Unhandled error in RepostFailedEntries");
                return Results.StatusCode(500);
            }
        }

        public static async Task<IResult> GetFailedEntries(
            int id,
            HttpContext ctx,
            [FromServices] IEmployeeSalaryRepository repo,
            [FromServices] IUserRepository userRepo)
        {
            var authId = GetAuthUserId(ctx);
            var bearer = ctx.Request.Headers["Authorization"].FirstOrDefault() ?? "";
            var user = await userRepo.GetUserByAuthId(authId, bearer);
            if (user?.CompanyId == null) return Results.Unauthorized();

            var list = await repo.GetFailedEntriesAsync(user.CompanyId.Value, id);
            return Results.Ok(list);
        }

        public static async Task<IResult> EditEntryAndEmployee(
            int cycleId,
            int entryId,
            [FromBody] SalaryEntryEditDto dto,
            HttpContext ctx,
            [FromServices] IEmployeeSalaryRepository repo,
            [FromServices] IUserRepository userRepo,
            ILogger<EmployeeSalaryEndpoints> log)
        {
            var authId = GetAuthUserId(ctx);
            var bearer = ctx.Request.Headers["Authorization"].FirstOrDefault() ?? "";
            var user = await userRepo.GetUserByAuthId(authId, bearer);
            if (user?.CompanyId == null) return Results.Unauthorized();

            try
            {
                var updated = await repo.EditEntryAndEmployeeAsync(user.CompanyId.Value, cycleId, entryId, dto);
                if (updated is null) return Results.NotFound();
                return Results.Ok(updated);
            }
            catch (PayrollException ex)
            {
                log.LogWarning(ex, "EditEntryAndEmployee failure");
                return Results.BadRequest(new { error = ex.Message });
            }
            catch (Exception ex)
            {
                log.LogError(ex, "Unhandled error in EditEntryAndEmployee");
                return Results.StatusCode(500);
            }
        }


        public static async Task<IResult> SaveSalaryCycle(
        int id, SalaryCycleSaveDto dto, HttpContext ctx,
        IEmployeeSalaryRepository repo, IUserRepository userRepo,
        CompGateApiDbContext db,
        INotificationEventWriter notificationWriter)
        {
            var authId = GetAuthUserId(ctx);
            var token = ctx.Request.Headers["Authorization"].FirstOrDefault() ?? "";
            var me = await userRepo.GetUserByAuthId(authId, token);
            if (me?.CompanyId == null) return Results.Unauthorized();

            // Provide clear feedback: does cycle exist? is it already posted?
            var existing = await repo.GetSalaryCycleAsync(me.CompanyId.Value, id);
            if (existing == null)
                return Results.NotFound(new { error = "Salary cycle not found for this company.", cycleId = id });
            if (existing.PostedAt != null)
                return Results.BadRequest(new { error = "Salary cycle is already posted and cannot be edited.", cycleId = id });

            try
            {
                await using var transaction = await db.Database.BeginTransactionAsync(ctx.RequestAborted);
                var saved = await repo.SaveSalaryCycleAsync(me.CompanyId.Value, id, dto);
                if (saved == null)
                    return Results.BadRequest(new { error = "Unable to save salary cycle (validation failed).", cycleId = id });
                await notificationWriter.CreateForCompanyApproversAsync(
                    me.CompanyId.Value,
                    me.UserId,
                    "salary_cycle_edited",
                    "salary",
                    id.ToString(),
                    "Salary cycle updated",
                    $"Salaries for {NotificationMessageText.SalaryPeriod(saved.SalaryMonth, saved.AdditionalMonth)} were updated and are ready for review.",
                    $"salary:{id}:edited:{Guid.NewGuid():N}",
                    ctx.RequestAborted);
                await transaction.CommitAsync(ctx.RequestAborted);
                return Results.Ok(saved);
            }
            catch (InvalidOperationException ex)
            {
                return Results.BadRequest(new { error = ex.Message, cycleId = id });
            }
        }


        // ── ADMIN HANDLERS ────────────────────────────────────────────────────────────────
        public static async Task<IResult> AddEntriesToPostedSalaryCycle(
            int id,
            SalaryCycleAddEntriesDto dto,
            HttpContext ctx,
            IEmployeeSalaryRepository repo,
            IUserRepository userRepo,
            ILogger<EmployeeSalaryEndpoints> log)
        {
            var authId = GetAuthUserId(ctx);
            var token = ctx.Request.Headers["Authorization"].FirstOrDefault() ?? "";
            var me = await userRepo.GetUserByAuthId(authId, token);
            if (me?.CompanyId == null) return Results.Unauthorized();

            try
            {
                var updated = await repo.AddEntriesToPostedCycleAsync(me.CompanyId.Value, id, dto);
                if (updated == null)
                    return Results.NotFound(new { error = "Salary cycle not found for this company.", cycleId = id });
                return Results.Ok(updated);
            }
            catch (PayrollException ex)
            {
                log.LogWarning(ex, "AddEntriesToPostedSalaryCycle business-rule failure");
                return Results.BadRequest(new { error = ex.Message, cycleId = id });
            }
            catch (Exception ex)
            {
                log.LogError(ex, "Unhandled error in AddEntriesToPostedSalaryCycle");
                return Results.StatusCode(500);
            }
        }

        public static async Task<IResult> AdminGetSalaryCycles(
            [FromServices] IEmployeeSalaryRepository repo,
            [FromQuery] string? companyCode,
            [FromQuery] string? searchTerm,
            [FromQuery] string? searchBy,
            [FromQuery] DateTime? from,
            [FromQuery] DateTime? to,
            [FromQuery] int page = 1,
            [FromQuery] int limit = 50)
        {
            var total = await repo.AdminGetSalaryCyclesCountAsync(companyCode, searchTerm, searchBy, from, to);
            var list = await repo.AdminGetSalaryCyclesAsync(companyCode, searchTerm, searchBy, from, to, page, limit);

            return Results.Ok(new PagedResult<SalaryCycleAdminListItemDto>
            {
                Data = list.Data,
                Page = page,
                Limit = limit,
                TotalRecords = total,
                TotalPages = (int)Math.Ceiling(total / (double)limit)
            });
        }

        public static async Task<IResult> AdminGetSalaryCycleById(
            int id,
            [FromServices] IEmployeeSalaryRepository repo)
        {
            var dto = await repo.AdminGetSalaryCycleAsync(id);
            return dto == null ? Results.NotFound() : Results.Ok(dto);
        }

    }
}
