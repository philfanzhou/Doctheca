using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace Doctheca.Database.Entities;

[Table("document_parse_reviews")]
public sealed class ParseReviewEntity
{
    [Key, Column("parse_id")] public Guid ParseId { get; set; }
    [Column("revision")] public long Revision { get; set; }
    [Column("blocks", TypeName = "jsonb")] public required string Blocks { get; set; }
}

[Table("document_parse_review_images")]
public sealed class ParseReviewImageEntity
{
    [Column("parse_id")] public Guid ParseId { get; set; }
    [Column("id")] public Guid Id { get; set; }
    [Column("content_type")] public required string ContentType { get; set; }
    [Column("content")] public required byte[] Content { get; set; }
}
