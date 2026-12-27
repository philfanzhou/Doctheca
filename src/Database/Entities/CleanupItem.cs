using System.ComponentModel.DataAnnotations.Schema;

namespace Doctheca.Database.Entities;

[Table("document_cleanup")]
public sealed class CleanupItem
{
    [Column("id")] public Guid Id { get; set; } = Guid.NewGuid();
    [Column("owner_id")] public Guid OwnerId { get; set; }
    [Column("kind")] public required string Kind { get; set; }
    [Column("target_id")] public Guid TargetId { get; set; }
    [Column("remote_job")] public Guid? RemoteJob { get; set; }
    [Column("object_key")] public string? ObjectKey { get; set; }
    [Column("scope")] public string? Scope { get; set; }
    [Column("state")] public string State { get; set; } = "pending";
    [Column("attempts")] public int Attempts { get; set; }
    [Column("created_at")] public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    [Column("due")] public DateTimeOffset Due { get; set; } = DateTimeOffset.UtcNow;
    [Column("observed")] public DateTimeOffset? Observed { get; set; }
    [Column("fingerprint")] public string? Fingerprint { get; set; }
    [Column("sha256")] public string? Digest { get; set; }
    [Column("media_type")] public string? MediaType { get; set; }
    [Column("backup")] public byte[]? Backup { get; set; }
}
