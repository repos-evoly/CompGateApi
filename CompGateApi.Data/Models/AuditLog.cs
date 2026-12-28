using System;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace CompGateApi.Data.Models
{
    [Table("AuditLogs")]
    [Microsoft.EntityFrameworkCore.Index(nameof(CorrelationId))]
    [Microsoft.EntityFrameworkCore.Index(nameof(SessionCorrelationId))]
    public class AuditLog : Auditable
    {
        [Key]
        public long Id { get; set; }

        [MaxLength(64)] public string? CorrelationId { get; set; }
        [MaxLength(64)] public string? SessionCorrelationId { get; set; }
        [MaxLength(64)] public string? TokenId { get; set; }
        public int? LoginEventId { get; set; }
        [MaxLength(64)] public string? ClientIpAddress { get; set; }
        public int? ClientPort { get; set; }
        [MaxLength(128)] public string? WafRequestId { get; set; }
        [MaxLength(16)] public string? ClientType { get; set; }
        [MaxLength(64)] public string? DeviceCorrelationId { get; set; }
        public DateTimeOffset? MfaVerifiedAt { get; set; }
        [MaxLength(64)] public string? AuthenticationStatus { get; set; }
        [MaxLength(64)] public string? AuthorizationStatus { get; set; }
        [MaxLength(64)] public string? BusinessOutcome { get; set; }
        [MaxLength(64)] public string? TransactionId { get; set; }
        [MaxLength(128)] public string? BankReference { get; set; }
        [MaxLength(64)] public string? FailureCode { get; set; }

        public int? AuthUserId { get; set; }
        public int? AppUserId { get; set; }
        public int? CompanyId { get; set; }

        [MaxLength(200)]
        public string? Username { get; set; }
        [MaxLength(200)]
        public string? Role { get; set; }

        [MaxLength(10)]
        public string Method { get; set; } = string.Empty;
        [MaxLength(512)]
        public string Path { get; set; } = string.Empty;
        [MaxLength(1024)]
        public string? QueryString { get; set; }
        [MaxLength(256)]
        public string? RouteName { get; set; }

        // ── Client / Network ────────────────────────────────────────────────
        [MaxLength(64)]
        public string? Ip { get; set; }
        [MaxLength(512)]
        public string? UserAgent { get; set; }

        // ── Result ──────────────────────────────────────────────────────────
        public int StatusCode { get; set; }
        public long DurationMs { get; set; }

        // ── Bodies (trimmed for size) ───────────────────────────────────────
        public string? RequestBody { get; set; }
        public string? ResponseBody { get; set; }

        // ── Extra (free-form JSON) ──────────────────────────────────────────
        public string? ExtrasJson { get; set; }

        // ── When ────────────────────────────────────────────────────────────
    }
}
