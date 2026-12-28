using System.Security.Claims;
using System.Text.Json;
using CompGateApi.Abstractions;
using CompGateApi.Core.Abstractions;
using CompGateApi.Core.Authentication;
using CompGateApi.Core.Dtos;
using CompGateApi.Data.Context;
using CompGateApi.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace CompGateApi.Endpoints;

public sealed class CompanyWebAccessEndpoints : IEndpoints
{
    public void RegisterEndpoints(WebApplication app)
    {
        var access = app.MapGroup("/api/company-access");
        access.MapGet("/admin-sign-in", async (HttpContext context, CompGateApiDbContext db) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            var allowed = int.TryParse(context.User.FindFirst("sub")?.Value, out var id) &&
                await db.Users.AnyAsync(u => u.AuthUserId == id && u.IsActive && u.CompanyId == null && u.Role.IsGlobal, context.RequestAborted);
            return Results.Ok(new { status = allowed ? "approved" : "inactiveUser" });
        }).RequireAuthorization(policy => policy.AddAuthenticationSchemes(CompanyWebAccessAuthentication.Scheme)
            .RequireAuthenticatedUser().RequireClaim(CompanyWebAccessAuthentication.ScopeClaim, "admin-sign-in"));
        access.MapGet("/sign-in", SignInAsync).RequireAuthorization(policy =>
            policy.AddAuthenticationSchemes(CompanyWebAccessAuthentication.Scheme)
                .RequireAuthenticatedUser()
                .RequireClaim(CompanyWebAccessAuthentication.ScopeClaim, "sign-in"));

        var info = access.MapGroup("/{code}/information").RequireAuthorization(policy =>
            policy.AddAuthenticationSchemes(CompanyWebAccessAuthentication.Scheme)
                .RequireAuthenticatedUser()
                .RequireClaim(CompanyWebAccessAuthentication.ScopeClaim, "information"));
        info.MapGet("/", ReadInformationAsync);
        info.MapPost("/", SaveInformationAsync);

        var documents = access.MapGroup("/{code}/documents").RequireAuthorization(policy =>
            policy.AddAuthenticationSchemes(CompanyWebAccessAuthentication.Scheme)
                .RequireAuthenticatedUser()
                .RequireClaim(CompanyWebAccessAuthentication.ScopeClaim, "documents"));
        documents.MapGet("/", ReadDocumentsAsync);
        documents.MapPost("/", UploadDocumentsAsync);
        documents.MapPost("/{id:guid}/delete", DeleteDocumentAsync);
    }

    public static async Task<IResult> SignInAsync(HttpContext context, CompGateApiDbContext db, IUserRepository users)
    {
        context.Response.Headers.CacheControl = "no-store";
        var user = await ReadUserAsync(context, db);
        var company = user?.Company;
        if (user is null || company is null) return Results.Ok(new { status = "companyUnavailable" });
        if (!user.IsActive || (company.RegistrationStatus == RegistrationStatus.Approved && !company.IsActive)) return Results.Ok(new { status = "inactiveUser" });

        var profile = company.RegistrationStatus == RegistrationStatus.Approved
            ? await users.GetUserByAuthId(user.AuthUserId, authToken: null)
            : null;
        return Results.Ok(new
        {
            status = JsonNamingPolicy.CamelCase.ConvertName(company.RegistrationStatus.ToString()),
            message = company.RegistrationStatusMessage,
            companyCode = company.Code,
            completion = user.IsCompanyAdmin ? company.RegistrationStatus switch
            {
                RegistrationStatus.MissingsDocuments => "documents",
                RegistrationStatus.MissingInformation => "information",
                _ => null
            } : null,
            profile = profile is null ? null : new
            {
                profile.Accounts,
                profile.IsCompanyAdmin,
                profile.Permissions,
                profile.ServicePackageId,
                profile.EnabledTransactionCategories
            }
        });
    }

    private static async Task<IResult> ReadInformationAsync(string code, HttpContext context, CompGateApiDbContext db)
    {
        var user = await FindCompletionUserAsync(code, RegistrationStatus.MissingInformation, context, db);
        if (user?.Company is not { } company) return Results.Forbid();
        return Results.Ok(new
        {
            company.Code,
            company.RegistrationStatusMessage,
            company.KycBranchId,
            company.KycLegalCompanyName,
            company.KycLegalCompanyNameLt,
            company.KycMobile,
            company.KycNationality,
            company.KycCity,
            adminContact = new { user.FirstName, user.LastName, user.Phone }
        });
    }

    private static async Task<IResult> SaveInformationAsync(string code, PublicEditUserDto dto, HttpContext context, CompGateApiDbContext db)
    {
        var user = await FindCompletionUserAsync(code, RegistrationStatus.MissingInformation, context, db);
        if (user is null) return Results.Forbid();
        return await CompanyEndpoints.SaveCompanyContactAsync(user, dto, db);
    }

    private static async Task<IResult> ReadDocumentsAsync(string code, HttpContext context, CompGateApiDbContext db, IAttachmentRepository attachments)
    {
        var user = await FindCompletionUserAsync(code, RegistrationStatus.MissingsDocuments, context, db);
        if (user?.Company is not { } company) return Results.Forbid();
        return Results.Ok(new { company.RegistrationStatusMessage, attachments = await attachments.GetByCompany(company.Id) });
    }

    private static async Task<IResult> UploadDocumentsAsync(string code, HttpContext context, CompGateApiDbContext db, IAttachmentRepository attachments)
    {
        var user = await FindCompletionUserAsync(code, RegistrationStatus.MissingsDocuments, context, db);
        if (user?.Company is not { } company) return Results.Forbid();
        var createdBy = user.Email.Length <= 30 ? user.Email : user.AuthUserId.ToString();
        return await CompanyAttachmentsEndpoints.UploadBatchForCompany(attachments, context.Request, company, createdBy);
    }

    private static async Task<IResult> DeleteDocumentAsync(string code, Guid id, HttpContext context, CompGateApiDbContext db, IAttachmentRepository attachments)
    {
        var user = await FindCompletionUserAsync(code, RegistrationStatus.MissingsDocuments, context, db);
        if (user?.Company is not { } company) return Results.Forbid();
        if (!await db.Attachments.AnyAsync(a => a.Id == id && a.CompanyId == company.Id, context.RequestAborted))
            return Results.NotFound();
        return await CompanyAttachmentsEndpoints.DeleteAttachmentAsync(attachments, id);
    }

    private static async Task<User?> FindCompletionUserAsync(
        string code, RegistrationStatus status, HttpContext context, CompGateApiDbContext db)
    {
        context.Response.Headers.CacheControl = "no-store";
        var user = await ReadUserAsync(context, db);
        return user is { IsActive: true, IsCompanyAdmin: true, Company: { } company } &&
            company.Code == code && context.User.FindFirstValue("company_code") == code &&
            company.RegistrationStatus == status ? user : null;
    }

    private static async Task<User?> ReadUserAsync(HttpContext context, CompGateApiDbContext db)
    {
        if (!int.TryParse(context.User.FindFirstValue("sub"), out var authId) || authId <= 0) return null;
        var users = await db.Users.Include(u => u.Company).Where(u => u.AuthUserId == authId && u.CompanyId != null)
            .Take(2).ToListAsync(context.RequestAborted);
        return users.Count == 1 ? users[0] : null;
    }
}
