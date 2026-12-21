using VibeRails.Launches;

namespace VibeRails.Data.Sqlite;

public sealed partial class LaunchStore
{
    public async Task<IReadOnlyList<LaunchAttachment>> ListAttachmentsAsync(string definitionId, CancellationToken ct = default)
    {
        using var db = Open();
        using var cmd = Command(db, "SELECT Id,Name,MimeType,Size,CreatedUTC FROM DefinitionAttachments WHERE DefinitionId=$id AND RemovedUTC IS NULL ORDER BY CreatedUTC,Id;", null, ("$id", definitionId));
        using var r = await cmd.ExecuteReaderAsync(ct);
        List<LaunchAttachment> results = [];
        while (await r.ReadAsync(ct)) results.Add(new(r.GetString(0), definitionId, r.GetString(1), r.GetString(2), r.GetInt64(3), Date(r.GetString(4))));
        return results;
    }

    public async Task<LaunchAttachment> AddAttachmentAsync(string definitionId, string name, string mimeType, byte[] content, CancellationToken ct = default, bool forTool = false)
    {
        using var db = Open();
        using var tx = db.BeginTransaction(deferred: false);
        using (var owner = Command(db, "SELECT 1 FROM LaunchPresets WHERE Id=$id AND RetiredUTC IS NULL;", tx, ("$id", definitionId)))
            if (await owner.ExecuteScalarAsync(ct) is null) throw new LaunchValidationException("The attachment owner is unavailable.");
        using (var count = Command(db, "SELECT count(*) FROM DefinitionAttachments WHERE DefinitionId=$id AND RemovedUTC IS NULL;", tx, ("$id", definitionId)))
            if (Convert.ToInt64(await count.ExecuteScalarAsync(ct)) >= 40) throw new LaunchValidationException("A definition can have at most 40 current attachments.");
        if (forTool)
        {
            if (content.Length > LaunchToolLimits.FileBytes)
                throw new LaunchValidationException("Tool attachments must be at most 16 MiB.");
            // The same immediate transaction protects the retained quota and the insert.
            using var usage = Command(db, """
                SELECT count(*), coalesce(sum(Size),0) FROM DefinitionAttachments WHERE DefinitionId=$id;
                """, tx, ("$id", definitionId));
            using var reader = await usage.ExecuteReaderAsync(ct);
            await reader.ReadAsync(ct);
            if (reader.GetInt64(0) >= LaunchToolLimits.RetainedFiles ||
                reader.GetInt64(1) > LaunchToolLimits.RetainedBytes - content.Length)
                throw new LaunchValidationException("Tool uploads are limited to 256 retained attachments and 64 MiB per definition, including removed files.");
        }
        var attachment = new LaunchAttachment("att_" + Guid.NewGuid().ToString("N"), definitionId, name, mimeType, content.LongLength, DateTime.UtcNow);
        using var cmd = Command(db, "INSERT INTO DefinitionAttachments(Id,DefinitionId,Name,MimeType,Size,CreatedUTC,Content) VALUES($id,$owner,$name,$mime,$size,$now,$content);", tx,
            ("$id", attachment.Id), ("$owner", definitionId), ("$name", name), ("$mime", mimeType),
            ("$size", content.LongLength), ("$now", Stamp(attachment.CreatedUtc)), ("$content", content));
        await cmd.ExecuteNonQueryAsync(ct);
        tx.Commit();
        return attachment;
    }

    public async Task<LaunchAttachmentContent?> ReadAttachmentAsync(string definitionId, string attachmentId, CancellationToken ct = default, bool forTool = false)
        => await ReadAttachmentCoreAsync(definitionId, attachmentId, false, forTool, ct);

    public async Task<LaunchAttachmentContent?> ReadRunAttachmentAsync(string project, string runId, string attachmentId, CancellationToken ct = default, bool forTool = false)
    {
        var run = await GetRunAsync(runId, ct);
        if (run is null || run.ProjectPath != project || run.Snapshot.AttachmentIds?.Contains(attachmentId) != true) return null;
        return await ReadAttachmentCoreAsync(run.DefinitionId, attachmentId, true, forTool, ct);
    }

    private async Task<LaunchAttachmentContent?> ReadAttachmentCoreAsync(string definitionId, string attachmentId, bool retained, bool forTool, CancellationToken ct)
    {
        using var db = Open();
        using var cmd = Command(db, """
            SELECT Name,MimeType,Size,CreatedUTC,
                CASE WHEN $tool AND (MimeType='application/pdf' OR length(Content) >
                    CASE WHEN MimeType LIKE 'image/%' THEN $image ELSE $file END) THEN NULL ELSE Content END
            FROM DefinitionAttachments WHERE Id=$id AND DefinitionId=$owner AND (RemovedUTC IS NULL OR $retained=1);
            """, null, ("$id", attachmentId), ("$owner", definitionId), ("$retained", retained),
            ("$tool", forTool), ("$image", LaunchToolLimits.ImageBytes), ("$file", LaunchToolLimits.FileBytes));
        using var r = await cmd.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct)) return null;
        if (r.IsDBNull(4)) throw new LaunchValidationException("Open PDFs, images over 5 MiB and files over 16 MiB in the editor.");
        return new(new(attachmentId, definitionId, r.GetString(0), r.GetString(1), r.GetInt64(2), Date(r.GetString(3))), (byte[])r[4]);
    }

    public async Task<bool> RemoveAttachmentAsync(string definitionId, string attachmentId, CancellationToken ct = default)
    {
        using var db = Open();
        using var cmd = Command(db, "UPDATE DefinitionAttachments SET RemovedUTC=$now WHERE Id=$id AND DefinitionId=$owner AND RemovedUTC IS NULL;", null,
            ("$now", Stamp(DateTime.UtcNow)), ("$id", attachmentId), ("$owner", definitionId));
        return await cmd.ExecuteNonQueryAsync(ct) == 1;
    }
}
