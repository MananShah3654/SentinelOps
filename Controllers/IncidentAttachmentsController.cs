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
    private const int MaxNameLength = 100;
    private const int MaxSameNameFiles = 100;
    private const string OriginalNameKey = "originalName";

    // Page tokens say which folder layout they belong to.
    private const string CurrentLayoutToken = "current:";
    private const string OldLayoutToken = "old:";

    private static readonly HashSet<string> AllowedExtensions =
        new(StringComparer.OrdinalIgnoreCase) { ".txt", ".log", ".png", ".jpg" };

    // POST /api/incidents/{id}/attachments
    [HttpPost]
    [Consumes("multipart/form-data")]
    [RequestSizeLimit(6 * 1024 * 1024)]
    [ProducesResponseType(StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Upload(
        Guid id,
        [FromForm] UploadAttachment form,
        CancellationToken ct)
    {
        var serviceName = await FindServiceName(id, ct);
        if (serviceName is null)
            return NotFound();

        var file = form.File;
        if (file is null || file.Length == 0 || file.Length > MaxFileSize)
            return BadRequest("Choose a file from 1 byte to 5 MiB.");

        var extension = Path.GetExtension(file.FileName).ToLowerInvariant();
        if (!AllowedExtensions.Contains(extension))
            return BadRequest("Allowed: .txt, .log, .png, .jpg.");

        // Never use the client's file name as-is: drop folders and unsafe characters.
        var originalName = file.FileName[(file.FileName.LastIndexOfAny(['/', '\\']) + 1)..];
        var baseName = CleanSegment(Path.GetFileNameWithoutExtension(originalName), "file");
        var prefix = Prefix(serviceName, id);

        // task.txt, then task (2).txt, ... so an existing file is never overwritten.
        for (var copy = 1; copy <= MaxSameNameFiles; copy++)
        {
            var name = copy == 1 ? baseName + extension : $"{baseName} ({copy}){extension}";

            try
            {
                await using var stream = file.OpenReadStream();
                await blobs.GetBlobClient(prefix + name).UploadAsync(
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
            }
            catch (RequestFailedException ex) when (
                ex.ErrorCode == "BlobAlreadyExists")
            {
                continue;
            }

            return CreatedAtAction(
                nameof(Download),
                new { id, name },
                new { name, originalName, size = file.Length });
        }

        return Conflict("Too many files with this name. Rename the file and try again.");
    }

    // GET /api/incidents/{id}/attachments
    [HttpGet]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> List(Guid id, CancellationToken ct)
    {
        var serviceName = await FindServiceName(id, ct);
        if (serviceName is null)
            return NotFound();

        var files = new List<object>();

        foreach (var prefix in new[] { Prefix(serviceName, id), OldPrefix(id) })
        {
            await foreach (var blob in blobs.GetBlobsAsync(
                traits: BlobTraits.Metadata,
                states: BlobStates.None,
                prefix: prefix,
                cancellationToken: ct))
            {
                files.Add(ToListItem(blob, prefix));

                if (files.Count == MaxListItems)
                    return Ok(files);
            }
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

        var serviceName = await FindServiceName(id, ct);
        if (serviceName is null)
            return NotFound();

        // Current folder first, then files uploaded under the old layout.
        var old = false;
        string? azureToken = null;
        if (continuationToken is not null)
        {
            old = continuationToken.StartsWith(OldLayoutToken, StringComparison.Ordinal);
            var marker = old ? OldLayoutToken : CurrentLayoutToken;
            if (!continuationToken.StartsWith(marker, StringComparison.Ordinal))
                return BadRequest("The supplied continuation token was rejected.");

            azureToken = continuationToken[marker.Length..];
        }

        var prefix = old ? OldPrefix(id) : Prefix(serviceName, id);
        var pages = blobs.GetBlobsAsync(
                traits: BlobTraits.Metadata,
                states: BlobStates.None,
                prefix: prefix,
                cancellationToken: ct)
            .AsPages(string.IsNullOrEmpty(azureToken) ? null : azureToken, pageSize);

        var items = new List<object>();
        string? next = null;

        try
        {
            // Read one page only; the client asks for the next with the token.
            await foreach (var page in pages)
            {
                items.AddRange(page.Values.Select(blob => ToListItem(blob, prefix)));
                next = page.ContinuationToken;
                break;
            }
        }
        catch (RequestFailedException ex) when (
            continuationToken is not null && ex.Status == 400)
        {
            return BadRequest("The supplied continuation token was rejected.");
        }

        var nextToken = !string.IsNullOrEmpty(next)
            ? (old ? OldLayoutToken : CurrentLayoutToken) + next
            : old ? null : OldLayoutToken;

        return Ok(new { items, continuationToken = nextToken });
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
        // Only names this API could have saved are valid.
        var extension = Path.GetExtension(name);
        if (!AllowedExtensions.Contains(extension) || name.Contains('/') || name.Contains('\\'))
            return NotFound();

        var serviceName = await FindServiceName(id, ct);
        if (serviceName is null)
            return NotFound();

        foreach (var prefix in new[] { Prefix(serviceName, id), OldPrefix(id) })
        {
            try
            {
                var response = await blobs.GetBlobClient(prefix + name)
                    .DownloadStreamingAsync(cancellationToken: ct);

                var downloadName = ReadOriginalName(response.Value.Details.Metadata, name);
                return File(response.Value.Content, "application/octet-stream", downloadName);
            }
            catch (RequestFailedException ex) when (
                ex.Status == 404 && ex.ErrorCode == "BlobNotFound")
            {
                // Try the next layout.
            }
        }

        return NotFound();
    }

    private Task<string?> FindServiceName(Guid id, CancellationToken ct) =>
        db.Incidents
            .Where(incident => incident.Id == id)
            .Select(incident => incident.ServiceName)
            .FirstOrDefaultAsync(ct);

    // {service name}/{incident id}/ - the ID keeps incidents with the same name apart.
    private static string Prefix(string serviceName, Guid id) =>
        $"{CleanSegment(serviceName, "unnamed")}/{id:D}/";

    // Files uploaded before the service-name folders were added.
    private static string OldPrefix(Guid id) => $"{id:D}/";

    // Makes text safe to use as one folder or file name inside a blob path.
    private static string CleanSegment(string value, string fallback)
    {
        var cleaned = new string(value
            .Select(c => char.IsControl(c) || "/\\?#%".Contains(c) ? '_' : c)
            .Take(MaxNameLength)
            .ToArray())
            .Trim(' ', '.');

        return cleaned.Length == 0 ? fallback : cleaned;
    }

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
