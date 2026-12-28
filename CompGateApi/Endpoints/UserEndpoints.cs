using Microsoft.EntityFrameworkCore;
using CompGateApi.Data.Models;
using CompGateApi.Core.Abstractions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Microsoft.AspNetCore.Authorization;
using System.Security.Claims;
using CompGateApi.Abstractions;
using CompGateApi.Core.Dtos;
using System.Text.Json;
using AutoMapper;
using System.Net.Http.Headers;

namespace CompGateApi.Endpoints
{
    public class UserEndpoints : IEndpoints
    {
        public void RegisterEndpoints(WebApplication app)
        {

            // app.MapPost("/api/users/register", RegisterCompany)
            //    .WithName("RegisterCompany")
            //    .Accepts<CompanyRegistrationDto>("application/json")
            //    .Produces(200)
            //    .Produces(400);

            var users = app.MapGroup("/api/users").RequireAuthorization("VerifiedUser");

            users.MapPost("/add", AddUser).RequireAuthorization("RequireAdminUser")
               .Produces(200)
               .Produces(400);

            users.MapGet("/", GetUsers).RequireAuthorization("RequireAdminUser")
                 .WithName("GetUsers")
                 .Produces<PagedResult<UserDetailsDto>>(200);

            users.MapGet("/{id}", GetUserById)
                 .WithName("GetUserById")
                 .Produces<UserDetailsDto>(200)
                 .Produces(404);

            users.MapPut("/edit/{userId:int}", EditUser).RequireAuthorization("RequireAdminUser")
                 .WithName("EditUser")
                 .Produces<string>(200)      // your “User updated successfully.” message
                 .Produces(400);
            // POST alias for edit
            users.MapPost("/edit/{userId:int}/update", EditUser).RequireAuthorization("RequireAdminUser")
                 .Produces<string>(200)
                 .Produces(400);

            users.MapPut("/edit-permissions/{userId:int}", EditUserRolePermissions)
                 .WithName("EditUserPermissions")
                 .Produces<string>(200)
                 .Produces(400);
            // POST alias for edit-permissions
            users.MapPost("/edit-permissions/{userId:int}/update", EditUserRolePermissions)
                 .Produces<string>(200)
                 .Produces(400);

            users.MapGet("/{userId:int}/permissions", GetUserPermissions)
                 .WithName("GetUserPermissions")
                 .Produces<List<string>>(200)
                 .Produces(404);

            users.MapGet("/by-auth/{authId:int}", GetUserByAuthId)
                 .WithName("GetUserByAuthId")
                 .Produces<UserDetailsDto>(200)
                 .Produces(404);

            users.MapGet("/management", GetManagementUsers).RequireAuthorization("RequireAdminUser")
                 .WithName("GetManagementUsers")
                 .Produces<List<UserDetailsDto>>(200);

            users.MapPost("cookies/set", SetCookies)
                 .WithName("SetCookies")
                 .Produces<string>(200);

        }

        public class CookieDto
        {
            public Dictionary<string, string> Cookies { get; set; } = new Dictionary<string, string>();
        }


        public static async Task<IResult> SetCookies([FromBody] CookieDto cookieDto, HttpContext context)
        {
            // Define cookie options (customize as needed).
            var options = new CookieOptions
            {
                Expires = DateTimeOffset.Now.AddDays(15),
                HttpOnly = false,
                Secure = true,
                SameSite = SameSiteMode.Strict
            };

            // Iterate over the provided cookies and set each one.
            foreach (var kvp in cookieDto.Cookies)
            {
                context.Response.Cookies.Append(kvp.Key, kvp.Value, options);
            }

            await Task.CompletedTask;
            return Results.Ok("Cookies set successfully.");
        }

        public static async Task<IResult> RegisterCompany(
    [FromBody] CompanyRegistrationDto dto,
    [FromServices] ICompanyRepository companyRepo,
    [FromServices] IUserRepository userRepo,
    [FromServices] IHttpClientFactory httpFactory,
    ILogger<UserEndpoints> log)
        {
            // 0) Resolve or create the Company record
            var company = await companyRepo.GetByCodeAsync(dto.CompanyCode);
            if (company == null)
            {
                company = new Company { Code = dto.CompanyCode, Name = dto.CompanyCode };
                await companyRepo.CreateAsync(company);
            }
            // 1️⃣ Call Auth register
            var authPayload = new
            {
                username = dto.Username,
                fullNameLT = dto.FirstName,
                fullNameAR = dto.LastName,
                email = dto.Email,
                password = dto.Password,
                roleId = dto.RoleId
            };

            var http = httpFactory.CreateClient("AuthApi");
            var resp = await http.PostAsJsonAsync(
                "api/auth/register",
                authPayload);

            if (!resp.IsSuccessStatusCode)
                return Results.BadRequest("Auth registration failed.");

            var body = await resp.Content.ReadAsStringAsync();
            var reg = JsonSerializer.Deserialize<AuthRegisterResponseDto>(body,
                          new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
            if (reg.userId == 0)
                return Results.BadRequest("Auth returned invalid userId.");

            // 2️⃣ Persist local company user
            var user = new User
            {
                AuthUserId = reg.userId,
                CompanyId = company.Id,
                FirstName = dto.FirstName,
                LastName = dto.LastName,
                Email = dto.Email,
                Phone = dto.Phone,
                RoleId = dto.RoleId
            };

            if (!await userRepo.AddUser(user))
                return Results.BadRequest("Failed to save company user locally.");

            return Results.Ok(new
            {
                reg.message,
                LocalCompanyUserId = user.Id,
                AuthUserId = reg.userId
            });
        }

        /// <summary>
        /// Protected endpoint for admin panel to add back-office users.
        /// </summary>
        [Authorize]  // Optional if you want method-level; group-level is enough.
        public static async Task<IResult> AddUser(
     [FromBody] UserRegistrationDto dto,
     [FromServices] IUserRepository repo,
     [FromServices] IHttpClientFactory httpFactory,
     [FromServices] ILogger<UserEndpoints> logger,
     [FromServices] IHttpContextAccessor accessor
 )
        {
            // 1) Extract auth token
            var token = accessor.HttpContext?
                             .Request
                             .Headers["Authorization"]
                             .ToString()
                             .Replace("Bearer ", "");
            if (string.IsNullOrEmpty(token))
            {
                logger.LogError("Missing auth token.");
                return Results.BadRequest("Missing authentication token.");
            }

            // 2) Build Auth payload
            var authPayload = new
            {
                username = dto.Username,
                fullNameLT = dto.FirstName,
                fullNameAR = dto.LastName,
                email = dto.Email,
                password = dto.Password,
                roleId = dto.RoleId
            };

            // 3) Call Auth API
            var client = httpFactory.CreateClient("AuthApi");
            client.DefaultRequestHeaders.Authorization =
                new AuthenticationHeaderValue("Bearer", token);

            var resp = await client.PostAsJsonAsync(
                "api/auth/register",
                authPayload);

            if (!resp.IsSuccessStatusCode)
            {
                logger.LogError("Auth registration failed: {Status}", resp.StatusCode);
                return Results.BadRequest("Failed to register user in Auth system.");
            }

            var body = await resp.Content.ReadAsStringAsync();
            var reg = JsonSerializer.Deserialize<AuthRegisterResponseDto>(body,
                          new JsonSerializerOptions
                          { PropertyNameCaseInsensitive = true })!;
            if (reg.userId == 0)
                return Results.BadRequest("Auth returned invalid userId.");

            // 4) Persist locally
            var user = new User
            {
                AuthUserId = reg.userId,
                FirstName = dto.FirstName,
                LastName = dto.LastName,
                Email = dto.Email,
                Phone = dto.Phone,
                RoleId = dto.RoleId
            };

            if (!await repo.AddUser(user))
            {
                return Results.BadRequest("Failed to save user locally.");
            }

            return Results.Ok(new
            {
                Message = reg.message,
                LocalUserId = user.Id,
                AuthUserId = reg.userId
            });
        }

        public static async Task<IResult> AssignRole(
            [FromBody] AssignRoleDto assignRoleDto,
            [FromServices] IUserRepository userRepository,
            ILogger<UserEndpoints> logger)
        {
            logger.LogInformation("Assigning RoleId {RoleId} to UserId {UserId}", assignRoleDto.RoleId, assignRoleDto.UserId);

            var result = await userRepository.AssignRole(assignRoleDto.UserId, assignRoleDto.RoleId);
            return result ? Results.Ok("Role assigned successfully.") : Results.BadRequest("Failed to assign role.");
        }

        public static async Task<IResult> AssignUserPermissions(
     [FromBody] AssignUserPermissionsDto assignUserPermissionsDto,
     [FromServices] IUserRepository userRepository,
     ILogger<UserEndpoints> logger)
        {
            logger.LogInformation("Assigning Permissions to UserId {UserId}", assignUserPermissionsDto.UserId);

            var result = await userRepository.AssignUserPermissions(assignUserPermissionsDto.UserId, assignUserPermissionsDto.Permissions);
            return result ? Results.Ok("Permissions assigned successfully.") : Results.BadRequest("Failed to assign permissions.");
        }


        public static async Task<IResult> GetUsers(
    HttpContext ctx,
    [FromServices] IUserRepository repo,
    [FromQuery] string? searchTerm,
    [FromQuery] string? searchBy,
    [FromQuery] bool? hasCompany,
    [FromQuery] int? roleId,
    [FromQuery] int page = 1,
    [FromQuery] int limit = 50
)
        {
            // 1) Extract bearer token for any downstream Auth calls
            var token = ctx.Request.Headers["Authorization"]
                           .ToString()
                           .Replace("Bearer ", "");

            // 2) Fetch the filtered/paginated users
            var users = await repo.GetUsersAsync(
                searchTerm, searchBy, hasCompany, roleId, page, limit, token
            );

            // 3) Fetch the total COUNT of users matching the same filters
            var total = await repo.GetUsersCountAsync(
                searchTerm, searchBy, hasCompany, roleId
            );

            // 4) Compute total pages
            var totalPages = (int)Math.Ceiling(total / (double)limit);

            // 5) Return a PagedResult<T> just like your other endpoints
            return Results.Ok(new PagedResult<UserDetailsDto>
            {
                Data = users,
                Page = page,
                Limit = limit,
                TotalRecords = total,
                TotalPages = totalPages
            });
        }


        public static async Task<IResult> GetUserById(
            int id,
            HttpContext context,
            [FromServices] IUserRepository userRepository,
            ILogger<UserEndpoints> logger)
        {
            var authToken = context.Request.Headers["Authorization"]
                                   .ToString()
                                   .Replace("Bearer ", "");
            if (string.IsNullOrEmpty(authToken))
                return Results.BadRequest("Missing authentication token.");

            var user = await userRepository.GetUserById(id, authToken);
            return user is null
                ? Results.NotFound("User not found.")
                : Results.Ok(user);
        }


        public static async Task<IResult> GetManagementUsers(
            HttpContext context,
            [FromServices] IUserRepository userRepository,
            ILogger<UserEndpoints> logger)
        {
            int currentUserId = AuthUserId(context);
            var authToken = context.Request.Headers["Authorization"].ToString().Replace("Bearer ", "");
            var currentUser = await userRepository.GetUserByAuthId(currentUserId, authToken);
            if (currentUser == null)
                return Results.BadRequest("Invalid user.");

            // Use the role from the fetched user details.
            if (currentUser.Role == null)
                return Results.BadRequest("User role information is missing.");

            string currentUserRole = currentUser.Role.NameLT;
            var managementUsers = await userRepository.GetManagementUsersAsync(currentUserRole);
            logger.LogInformation("Retrieved {Count} management users.", managementUsers.Count);
            return Results.Ok(managementUsers);
        }

        public static async Task<IResult> GetUserByAuthId(
          int authId,
          HttpContext context,
          [FromServices] IUserRepository userRepository,
          ILogger<UserEndpoints> logger)
        {
            var authToken = context.Request.Headers["Authorization"].ToString().Replace("Bearer ", "");
            logger.LogInformation("Fetching user with AuthUserId {AuthId}", authId);
            var user = await userRepository.GetUserByAuthId(authId, authToken);
            return user != null ? Results.Ok(user) : Results.NotFound("User not found.");
        }



        public static async Task<IResult> EditUser(
            int userId,
            [FromBody] EditUserDto editUserDto,
            [FromServices] IUserRepository userRepository,
            ILogger<UserEndpoints> logger)
        {
            logger.LogInformation("Editing user with ID {UserId}", userId);

            var result = await userRepository.EditUser(userId, editUserDto);
            return result ? Results.Ok("User updated successfully.") : Results.BadRequest("Failed to update user.");
        }

        public static async Task<IResult> EditUserRolePermissions(
            int userId,
            [FromBody] AssignUserPermissionsDto assignUserPermissionsDto,
            HttpContext context, [FromServices] CompGateApi.Data.Context.CompGateApiDbContext db,
            [FromServices] IUserRepository userRepository,
            ILogger<UserEndpoints> logger)
        {
            if (!context.User.HasClaim("client_type", "admin"))
            {
                if (context.Items["AppUserId"] is not int caller || context.Items["CompanyId"] is not int company ||
                    userId == caller || !await db.Users.AnyAsync(u => u.Id == caller && u.IsCompanyAdmin && u.CompanyId == company) ||
                    !await db.Users.AnyAsync(u => u.Id == userId && u.CompanyId == company && !u.IsCompanyAdmin))
                    return Results.Forbid();
                var permissions = assignUserPermissionsDto.Permissions.Select(p => p.PermissionId).Distinct().ToArray();
                var roles = assignUserPermissionsDto.Permissions.Select(p => p.RoleId).Distinct().ToArray();
                if (await db.Permissions.CountAsync(p => permissions.Contains(p.Id) && !p.IsGlobal) != permissions.Length ||
                    await db.Roles.CountAsync(r => roles.Contains(r.Id) && !r.IsGlobal) != roles.Length)
                    return Results.Forbid();
            }
            logger.LogInformation("Editing permissions for UserId {UserId}", userId);

            var result = await userRepository.AssignUserPermissions(userId, assignUserPermissionsDto.Permissions);
            return result ? Results.Ok("User permissions updated successfully.") : Results.BadRequest("Failed to update user permissions.");
        }



        public static async Task<IResult> GetUserPermissions(
            int userId,
            [FromServices] IUserRepository userRepository,
            ILogger<UserEndpoints> logger)
        {
            logger.LogInformation("Fetching permissions for UserId {UserId}", userId);

            // Call the repository method to fetch permissions with status
            var permissions = await userRepository.GetUserPermissions(userId);

            if (permissions == null || !permissions.Any())
            {
                return Results.NotFound("No permissions found for this user.");
            }

            return Results.Ok(permissions); // Return permissions with 0/1 value
        }


        private static int AuthUserId(HttpContext context)
        {
            var userIdClaim = context.User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
            return int.TryParse(userIdClaim, out int userId) ? userId : 0;
        }

    }
}
