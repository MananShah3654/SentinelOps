using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SentinelOps.Data;

namespace SentinelOps.Controllers;

[ApiController]
[Route("api/incidents/{id:guid}/attachments")]
public class IncidentAttachmentsController(
    SentinelOpsDbContext db,
    BlobContainerClient blobs) : ControllerBase
{
    private const long MaxFileSize = 5 * 1024 * 1024;
    private const int MaxListItems = 100;

    private static readonly HashSet<string> AllowedExtensions =
        new(StringComparer.OrdinalIgnoreCase) { ".txt", ".log", ".png", ".jpg" };

    // POST /api/incidents/{id}/attachments
    [HttpPost]
    [Consumes("multipart/form-data")]
    [RequestSizeLimit(6 * 1024 * 1024)]
    [ProducesResponseType(StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Upload(
        Guid id,
        [FromForm] UploadAttachment form,
        CancellationToken ct)
    {
        if (!await IncidentExists(id, ct))
            return NotFound();

        var file = form.File;
        if (file is null || file.Length == 0 || file.Length > MaxFileSize)
            return BadRequest("Choose a file from 1 byte to 5 MiB.");

        var extension = Path.GetExtension(file.FileName);
        if (!AllowedExtensions.Contains(extension))
            return BadRequest("Allowed: .txt, .log, .png, .jpg.");

        // Generated name: never trust the client's file name.
        var name = Guid.NewGuid().ToString("N") + extension.ToLowerInvariant();
        var blob = blobs.GetBlobClient(Prefix(id) + name);

        await using var stream = file.OpenReadStream();
        await blob.UploadAsync(stream, overwrite: false, cancellationToken: ct);

        return CreatedAtAction(
            nameof(Download),
            new { id, name },
            new { name, size = file.Length });
    }

    // GET /api/incidents/{id}/attachments
    [HttpGet]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> List(Guid id, CancellationToken ct)
    {
        if (!await IncidentExists(id, ct))
            return NotFound();

        var prefix = Prefix(id);
        var files = new List<object>();

        await foreach (var blob in blobs.GetBlobsAsync(
            traits: BlobTraits.None,
            states: BlobStates.None,
            prefix: prefix,
            cancellationToken: ct))
        {
            files.Add(new
            {
                name = blob.Name[prefix.Length..],
                size = blob.Properties.ContentLength
            });

            if (files.Count == MaxListItems)
                break;
        }

        return Ok(files);
    }

    // GET /api/incidents/{id}/attachments/{name}
    [HttpGet("{name}")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Download(
        Guid id,
        string name,
        CancellationToken ct)
    {
        // Only names this API generated are valid: {32 hex chars}.{allowed ext}
        var extension = Path.GetExtension(name);
        if (!AllowedExtensions.Contains(extension) ||
            !Guid.TryParseExact(Path.GetFileNameWithoutExtension(name), "N", out _) ||
            name.Contains('/') || name.Contains('\\'))
            return NotFound();

        if (!await IncidentExists(id, ct))
            return NotFound();

        try
        {
            var response = await blobs.GetBlobClient(Prefix(id) + name)
                .DownloadStreamingAsync(cancellationToken: ct);

            return File(response.Value.Content, "application/octet-stream", name);
        }
        catch (RequestFailedException ex) when (
            ex.Status == 404 && ex.ErrorCode == "BlobNotFound")
        {
            return NotFound();
        }
    }

    private Task<bool> IncidentExists(Guid id, CancellationToken ct) =>
        db.Incidents.AnyAsync(incident => incident.Id == id, ct);

    private static string Prefix(Guid id) => $"{id:D}/";
}

public sealed class UploadAttachment
{
    public IFormFile? File { get; set; }
}
