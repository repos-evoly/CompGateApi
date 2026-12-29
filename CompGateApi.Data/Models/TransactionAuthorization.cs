using System.ComponentModel.DataAnnotations;
using Microsoft.EntityFrameworkCore;

namespace CompGateApi.Data.Models;

[Index(nameof(GrantHash), IsUnique = true)]
[Index(nameof(ExecutingResource), IsUnique = true)]
[Index(nameof(ExpiresAt))]
public sealed class TransactionAuthorization
{
    public Guid Id { get; set; }
    public int UserId { get; set; }
    public int CompanyId { get; set; }
    [MaxLength(64)] public string SessionIdHash { get; set; } = null!;
    [MaxLength(16)] public string TransactionType { get; set; } = null!;
    public int TransactionId { get; set; }
    [MaxLength(64)] public string TransactionHash { get; set; } = null!;
    [MaxLength(64)] public string? GrantHash { get; set; }
    [MaxLength(64)] public string? ExecutingResource { get; set; }
    [MaxLength(16)] public string Status { get; set; } = "Pending";
    public int FailedAttempts { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? AuthorizedAt { get; set; }
    public DateTimeOffset? ConsumedAt { get; set; }
    [Timestamp] public byte[] Version { get; set; } = null!;
}
