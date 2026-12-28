using Microsoft.EntityFrameworkCore;
using Doctheca.Database.Entities;
using Doctheca.Domain.Models;
using Doctheca.Domain.Repositories;

namespace Doctheca.Database.Repositories;

public class DocumentFileRepository : IDocumentFileRepository
{
    private readonly DocthecaDbContext _context;

    public DocumentFileRepository(DocthecaDbContext context)
    {
        _context = context;
    }

    public async Task AddAsync(DocumentFile model)
    {
        var entity = MapToEntity(model);
        await using var transaction = entity.StructaDocDocumentId != null && _context.Database.IsNpgsql()
            ? await _context.Database.BeginTransactionAsync() : null;
        if (entity.StructaDocDocumentId is Guid remote) await DeletionInventory.FenceAsync(_context, remote);
        _context.DocumentFiles.Add(entity);
        await _context.SaveChangesAsync();
        if (transaction != null) await transaction.CommitAsync();
        model.Id = entity.Id;
    }

    public async Task<DocumentFile?> GetByIdAsync(Guid id)
    {
        var entity = await _context.DocumentFiles.FindAsync(id);
        return entity != null ? MapToModel(entity) : null;
    }

    public async Task<(List<DocumentFileSummary> Items, int TotalCount)> GetSummaryPageAsync(
        int page, int size, string? fileName, string? parseStatus, string? sourceState, CancellationToken ct)
    {
        // Count and page must see the same latest parse while a worker publishes a result.
        await using var transaction = _context.Database.CurrentTransaction == null && _context.Database.IsRelational()
            ? await _context.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, ct) : null;
        var files = _context.DocumentFiles.AsNoTracking();
        if (!string.IsNullOrWhiteSpace(fileName))
            files = files.Where(file => file.FileName.ToLower().Contains(fileName.ToLower()));
        if (sourceState != null)
        {
            var withSource = sourceState == "with-source";
            files = files.Where(file =>
                (file.StructaDocDocumentId.HasValue || !string.IsNullOrWhiteSpace(file.FilePath)) == withSource);
        }

        // Match GetLatestByFileIdAsync. Never materialize markdown, layout or provider payloads.
        var parses = _context.DocumentParses.AsNoTracking();
        if (!string.IsNullOrEmpty(parseStatus))
        {
            files = parseStatus == "unparsed"
                ? files.Where(file => !parses.Any(p => p.DocumentFileId == file.Id))
                : files.Where(file => parses.Where(p => p.DocumentFileId == file.Id)
                    .OrderByDescending(p => p.Id).Select(p => p.Status).FirstOrDefault() == parseStatus);
        }

        var total = await files.CountAsync(ct);
        long offset = ((long)page - 1) * size;
        if (offset >= total) return ([], total);
        var window = files.OrderByDescending(file => file.CreatedAt).ThenByDescending(file => file.Id)
            .Skip((int)offset).Take(size);
        var rows = await (from file in window
                          from parse in parses.Where(p => p.DocumentFileId == file.Id)
                              .OrderByDescending(p => p.Id).Take(1).DefaultIfEmpty()
                          orderby file.CreatedAt descending, file.Id descending
                          select new { File = file, parse.Status, parse.ErrorMessage, parse.ParsedAt })
            .ToListAsync(ct);
        if (transaction != null) await transaction.CommitAsync(ct);
        return (rows.Select(row => new DocumentFileSummary(MapToModel(row.File),
            row.Status, row.ErrorMessage, row.ParsedAt)).ToList(), total);
    }

    public async Task<(List<DocumentFile> Items, int TotalCount)> GetListAsync(int page, int size, string? fileName = null)
    {
        var query = _context.DocumentFiles.AsNoTracking();

        if (!string.IsNullOrWhiteSpace(fileName))
            query = query.Where(e => e.FileName.ToLower().Contains(fileName.ToLower()));

        var total = await query.CountAsync();
        var items = await query
            .OrderByDescending(e => e.CreatedAt)
            .Skip((page - 1) * size)
            .Take(size)
            .Select(e => MapToModel(e))
            .ToListAsync();

        return (items, total);
    }

    public async Task<bool> AttachStructaDocDocumentAsync(Guid id, Guid structaDocDocumentId)
    {
        await using var transaction = await _context.Database.BeginTransactionAsync();
        var entity = await StructureOwnership.LockDocumentAsync(_context, id);
        if (entity == null) return false;

        if (entity.StructaDocDocumentId != null) return entity.StructaDocDocumentId == structaDocDocumentId;
        await DeletionInventory.FenceAsync(_context, structaDocDocumentId);
        entity.StructaDocDocumentId = structaDocDocumentId;
        entity.UpdatedAt = DateTimeOffset.UtcNow;

        await _context.SaveChangesAsync();
        await transaction.CommitAsync();
        return true;
    }

    public async Task<IReadOnlyList<string>?> DeleteWithAudioAsync(Guid id)
    {
        await using var transaction = await _context.Database.BeginTransactionAsync();
        var file = await StructureOwnership.LockDocumentAsync(_context, id);
        if (file is null) return null;
        var tracks = await _context.DocumentStructureAudio.AsNoTracking().Where(audio => audio.DocumentFileId == id)
            .ToListAsync();
        var keys = tracks.Select(audio => audio.ObjectKey).ToList();
        await DeletionInventory.CaptureAsync(_context, file, null, tracks);
        file.CurrentStructureTreeId = null;
        await _context.SaveChangesAsync();
        // Clear optional parse references before the document's parses and trees cascade.
        await _context.DocumentStructureNodes.Where(node => node.DocumentFileId == id).ExecuteUpdateAsync(setters => setters
            .SetProperty(node => node.ParseId, (Guid?)null).SetProperty(node => node.StartSequence, (int?)null)
            .SetProperty(node => node.EndSequence, (int?)null));
        _context.DocumentFiles.Remove(file);
        await _context.SaveChangesAsync();
        await transaction.CommitAsync();
        _context.ChangeTracker.Clear();
        return keys;
    }

    private static DocumentFileEntity MapToEntity(DocumentFile model) => new()
    {
        Id = model.Id,
        FileName = model.FileName,
        FilePath = model.FilePath,
        StructaDocDocumentId = model.StructaDocDocumentId,
        ContentType = model.ContentType,
        CreatedBy = model.CreatedBy,
        Subject = model.Subject,
        Grade = model.Grade,
        Year = model.Year,
        StructureDefinitionId = model.StructureDefinitionId,
        CreatedAt = model.CreatedAt,
        UpdatedAt = model.UpdatedAt,
    };

    private static DocumentFile MapToModel(DocumentFileEntity entity) => new()
    {
        Id = entity.Id,
        FileName = entity.FileName,
        FilePath = entity.FilePath,
        StructaDocDocumentId = entity.StructaDocDocumentId,
        ContentType = entity.ContentType,
        CreatedBy = entity.CreatedBy,
        Subject = entity.Subject,
        Grade = entity.Grade,
        Year = entity.Year,
        StructureDefinitionId = entity.StructureDefinitionId,
        CreatedAt = entity.CreatedAt,
        UpdatedAt = entity.UpdatedAt,
    };
}
