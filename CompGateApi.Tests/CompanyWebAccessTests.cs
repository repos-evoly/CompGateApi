using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using AutoMapper;
using CompGateApi.Core.Abstractions;
using CompGateApi.Core.Authentication;
using CompGateApi.Core.Dtos;
using CompGateApi.Core.Repositories;
using CompGateApi.Core.Startup;
using CompGateApi.Data.Context;
using CompGateApi.Data.Models;
using CompGateApi.Data.Repositories;
using CompGateApi.Endpoints;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Tokens;
using Xunit;

namespace CompGateApi.Tests;

public sealed class CompanyWebAccessTests
{
    private const string Key = "company-web-access-test-key-at-least-thirty-two-bytes";
    private const string Issuer = "issuer-test";
    private const string SessionAudience = "session-test";

    [Theory]
    [InlineData(RegistrationStatus.MissingsDocuments, "missingsDocuments", "documents")]
    [InlineData(RegistrationStatus.MissingInformation, "missingInformation", "information")]
    [InlineData(RegistrationStatus.MissingKyc, "missingKyc", null)]
    [InlineData(RegistrationStatus.UnderReview, "underReview", null)]
    [InlineData(RegistrationStatus.Approved, "approved", null)]
    public async Task StatusEndpointReturnsTheCurrentDecisionAndOnlyApprovedProfiles(
        RegistrationStatus status, string expectedStatus, string? scope)
    {
        await using var fixture = await Fixture.Start(status);
        using var decisionResponse = await fixture.Send(HttpMethod.Get, "sign-in", Token("sign-in"));
        Assert.Equal(HttpStatusCode.OK, decisionResponse.StatusCode);
        var decision = await decisionResponse.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(expectedStatus, decision.GetProperty("status").GetString());
        Assert.Equal(scope, decision.GetProperty("completion").GetString());
        Assert.Equal("Bank explanation", decision.GetProperty("message").GetString());
        Assert.Equal(status == RegistrationStatus.Approved, decision.GetProperty("profile").ValueKind == JsonValueKind.Object);
    }

    [Fact]
    public async Task InformationCompletionIsBoundToItsCompanyAdminScopeAndCurrentStatus()
    {
        await using var fixture = await Fixture.Start(RegistrationStatus.MissingInformation);
        const string address = "123456/information";
        using var anonymous = await fixture.Send(HttpMethod.Get, address);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        using var wrongScope = await fixture.Send(HttpMethod.Get, address, Token("documents"));
        Assert.Equal(HttpStatusCode.Forbidden, wrongScope.StatusCode);
        using var wrongCompany = await fixture.Send(HttpMethod.Get, "654321/information", Token("information"));
        Assert.Equal(HttpStatusCode.Forbidden, wrongCompany.StatusCode);
        using var nonAdmin = await fixture.Send(HttpMethod.Get, address, Token("information", user: "43"));
        Assert.Equal(HttpStatusCode.Forbidden, nonAdmin.StatusCode);
        using var expired = await fixture.Send(HttpMethod.Get, address, Token("information", expired: true));
        Assert.Equal(HttpStatusCode.Unauthorized, expired.StatusCode);
        using var banking = await fixture.Send(HttpMethod.Get, "/banking-test", Token("information"));
        Assert.Equal(HttpStatusCode.Unauthorized, banking.StatusCode);
        using var read = await fixture.Send(HttpMethod.Get, address, Token("information"));
        var result = await read.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Original", result.GetProperty("adminContact").GetProperty("firstName").GetString());
        using var change = await fixture.Send(HttpMethod.Post, address, Token("information"),
            JsonContent.Create(new { firstName = "Updated", lastName = "Contact", phone = "0911111111" }));
        Assert.Equal(HttpStatusCode.NoContent, change.StatusCode);
        using var revised = await fixture.Send(HttpMethod.Get, address, Token("information"));
        Assert.Equal("Updated", (await revised.Content.ReadFromJsonAsync<JsonElement>())
            .GetProperty("adminContact").GetProperty("firstName").GetString());

        await fixture.SetStatus(RegistrationStatus.Approved);
        using var noLongerEditable = await fixture.Send(HttpMethod.Get, address, Token("information"));
        Assert.Equal(HttpStatusCode.Forbidden, noLongerEditable.StatusCode);
    }

    [Fact]
    public async Task DocumentCompletionShowsBankExplanationAndCannotDeleteAnotherCompanyDocument()
    {
        await using var fixture = await Fixture.Start(RegistrationStatus.MissingsDocuments);
        const string address = "123456/documents";
        var own = Guid.NewGuid();
        var other = Guid.NewGuid();
        await using (var scope = fixture.App.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<CompGateApiDbContext>();
            db.Attachments.AddRange(new Attachment { Id = own, CompanyId = 1, AttSubject = "Passport" },
                new Attachment { Id = other, CompanyId = 2, AttSubject = "Birth" });
            await db.SaveChangesAsync();
        }
        using var response = await fixture.Send(HttpMethod.Get, address, Token("documents"));
        var documents = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Bank explanation", documents.GetProperty("registrationStatusMessage").GetString());
        Assert.Equal(own, Assert.Single(documents.GetProperty("attachments").EnumerateArray()).GetProperty("id").GetGuid());
        using var denied = await fixture.Send(HttpMethod.Post, $"{address}/{other}/delete", Token("documents"));
        Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);
        using var deleted = await fixture.Send(HttpMethod.Post, $"{address}/{own}/delete", Token("documents"));
        Assert.Equal(HttpStatusCode.OK, deleted.StatusCode);

        using var form = new MultipartFormDataContent();
        form.Add(new ByteArrayContent(new byte[] { 1, 2, 3 }), "files", "test-passport.pdf");
        form.Add(new StringContent("Passport"), "Subject");
        form.Add(new StringContent("Bank requested document"), "Description");
        form.Add(new StringContent("untrusted@example.test"), "CreatedBy");
        using var upload = await fixture.Send(HttpMethod.Post, address, Token("documents"), form);
        Assert.Equal(HttpStatusCode.Created, upload.StatusCode);
        var saved = Assert.Single((await upload.Content.ReadFromJsonAsync<JsonElement>()).EnumerateArray());
        using var cleanUp = await fixture.Send(HttpMethod.Post,
            $"{address}/{saved.GetProperty("id").GetGuid()}/delete", Token("documents"));
        Assert.Equal(HttpStatusCode.OK, cleanUp.StatusCode);
        Assert.Equal("admin@example.test", saved.GetProperty("createdBy").GetString());
    }

    private static string Token(string scope, string user = "42", bool expired = false)
    {
        var now = DateTime.UtcNow;
        var claims = new[]
        {
            new Claim("sub", user), new Claim("company_code", "123456"),
            new Claim(CompanyWebAccessAuthentication.ScopeClaim, scope)
        };
        return new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(
            Issuer, CompanyWebAccessAuthentication.Audience, claims, now.AddMinutes(-2),
            now.AddMinutes(expired ? -1 : 10),
            new SigningCredentials(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(Key)), SecurityAlgorithms.HmacSha256)));
    }

    private sealed class Fixture(WebApplication app, HttpClient client) : IAsyncDisposable
    {
        public WebApplication App => app;

        public static async Task<Fixture> Start(RegistrationStatus status)
        {
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
            builder.Logging.ClearProviders();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            var database = Guid.NewGuid().ToString();
            builder.Services.AddDbContext<CompGateApiDbContext>(options => options.UseInMemoryDatabase(database));
            builder.Services.RegisterAuths(Issuer, SessionAudience, Key);
            builder.Services.AddHttpClient("BankApi", c => c.BaseAddress = new Uri("http://bank.example.test/"))
                .ConfigurePrimaryHttpMessageHandler(() => new BankStub());
            builder.Services.AddScoped<IUserRepository, UserRepository>();
            builder.Services.AddScoped<IAttachmentRepository, AttachmentRepository>();
            builder.Services.AddSingleton<IMapper>(new MapperConfiguration(c => c.CreateMap<Attachment, AttachmentDto>()).CreateMapper());
            var app = builder.Build();
            app.UseAuthentication();
            app.UseAuthorization();
            app.UseAlways200ResponseWrapper();
            new CompanyWebAccessEndpoints().RegisterEndpoints(app);
            app.MapGet("/banking-test", () => Results.NoContent()).RequireAuthorization("RequireCompanyUser");

            await using (var scope = app.Services.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<CompGateApiDbContext>();
                db.Companies.AddRange(
                    new Company { Id = 1, Code = "123456", RegistrationStatus = status, RegistrationStatusMessage = "Bank explanation" },
                    new Company { Id = 2, Code = "654321", RegistrationStatus = status });
                db.Roles.Add(new Role { Id = 1, NameLT = "CompanyManager" });
                db.Users.AddRange(
                    new User { Id = 1, AuthUserId = 42, CompanyId = 1, IsCompanyAdmin = true, RoleId = 1, FirstName = "Original", Email = "admin@example.test" },
                    new User { Id = 2, AuthUserId = 43, CompanyId = 1, RoleId = 1, Email = "employee@example.test" });
                await db.SaveChangesAsync();
            }

            await app.StartAsync();
            return new Fixture(app, new HttpClient { BaseAddress = new Uri(app.Urls.Single()) });
        }

        public async Task<HttpResponseMessage> Send(HttpMethod method, string path, string? token = null, HttpContent? body = null)
        {
            using var request = new HttpRequestMessage(method, path.StartsWith('/') ? path : $"/api/company-access/{path}") { Content = body };
            if (token is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            return await client.SendAsync(request);
        }

        public async Task SetStatus(RegistrationStatus status)
        {
            await using var scope = app.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<CompGateApiDbContext>();
            (await db.Companies.SingleAsync(c => c.Id == 1)).RegistrationStatus = status;
            await db.SaveChangesAsync();
        }

        public async ValueTask DisposeAsync()
        {
            client.Dispose();
            await app.DisposeAsync();
        }
    }

    private sealed class BankStub : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new { details = new { accounts = Array.Empty<object>() } })
            });
    }
}
