using System.ComponentModel.DataAnnotations;

namespace MediaApi.Models;

public sealed class OutboxMessage
{
    public Guid Id { get; set; } = Guid.NewGuid();

    [Required]
    [MaxLength(200)]
    public string Type { get; set; } = string.Empty;

    [Required]
    public string Payload { get; set; } = string.Empty;

    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;

    public DateTime NextAttemptAtUtc { get; set; } = DateTime.UtcNow;

    public int Attempts { get; set; }

    public DateTime? SentAtUtc { get; set; }

    [MaxLength(64)]
    public string? LeaseOwner { get; set; }

    public DateTime? LeaseUntilUtc { get; set; }

    [MaxLength(2000)]
    public string? LastError { get; set; }
}
