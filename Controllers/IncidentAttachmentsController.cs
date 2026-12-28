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
    private const int MaxOriginalNameLength = 100;
    private const string OriginalNameKey = "originalName";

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

        // Keep the client's file name only as a label (blob metadata).
        // Path.GetFileName drops any folder part such as C:\secret\x.txt.
        var originalName = Path.GetFileName(file.FileName);
        if (originalName.Length > MaxOriginalNameLength)
            originalName = originalName[..MaxOriginalNameLength];

        await using var stream = file.OpenReadStream();
        await blob.UploadAsync(
            stream,
            new BlobUploadOptions
            {
                // Metadata values must be ASCII-safe, so URL-encode the name.
                Metadata = new Dictionary<string, string>
                {
                    [OriginalNameKey] = Uri.EscapeDataString(originalName)
                },
                // Same as overwrite: false (fail if the blob already exists).
                Conditions = new BlobRequestConditions { IfNoneMatch = ETag.All }
            },
            ct);

        return CreatedAtAction(
            nameof(Download),
            new { id, name },
            new { name, originalName, size = file.Length });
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
            traits: BlobTraits.Metadata,
            states: BlobStates.None,
            prefix: prefix,
            cancellationToken: ct))
        {
            files.Add(ToListItem(blob, prefix));

            if (files.Count == MaxListItems)
                break;
        }

        return Ok(files);
    }

    // GET /api/incidents/{id}/attachments/page?pageSize=20&continuationToken=...
    [HttpGet("page")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> ListPage(
        Guid id,
        CancellationToken ct,
        [FromQuery] int pageSize = 20,
        [FromQuery] string? continuationToken = null)
    {
        if (pageSize is < 1 or > MaxListItems)
            return BadRequest($"pageSize must be between 1 and {MaxListItems}.");

        if (!await IncidentExists(id, ct))
            return NotFound();

        var prefix = Prefix(id);
        var pages = blobs.GetBlobsAsync(
                traits: BlobTraits.Metadata,
                states: BlobStates.None,
                prefix: prefix,
                cancellationToken: ct)
            .AsPages(continuationToken, pageSize);

        try
        {
            // Read one page only; the client asks for the next with the token.
            await foreach (var page in pages)
            {
                return Ok(new
                {
                    items = page.Values.Select(blob => ToListItem(blob, prefix)),
                    // The SDK returns an empty string on the last page.
                    continuationToken = string.IsNullOrEmpty(page.ContinuationToken)
                        ? null
                        : page.ContinuationToken
                });
            }
        }
        catch (RequestFailedException ex) when (
            continuationToken is not null && ex.Status == 400)
        {
            return BadRequest("The supplied continuation token was rejected.");
        }

        return Ok(new { items = Array.Empty<object>(), continuationToken = (string?)null });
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

            var downloadName = ReadOriginalName(response.Value.Details.Metadata, name);
            return File(response.Value.Content, "application/octet-stream", downloadName);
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

    private static object ToListItem(BlobItem blob, string prefix)
    {
        var name = blob.Name[prefix.Length..];
        return new
        {
            name,
            originalName = ReadOriginalName(blob.Metadata, name),
            size = blob.Properties.ContentLength
        };
    }

    // Older blobs have no metadata, so fall back to the generated name.
    private static string ReadOriginalName(
        IDictionary<string, string>? metadata, string fallback) =>
        metadata is not null &&
        metadata.TryGetValue(OriginalNameKey, out var encoded) &&
        !string.IsNullOrWhiteSpace(encoded)
            ? Uri.UnescapeDataString(encoded)
            : fallback;
}

public sealed class UploadAttachment
{
    public IFormFile? File { get; set; }
}
