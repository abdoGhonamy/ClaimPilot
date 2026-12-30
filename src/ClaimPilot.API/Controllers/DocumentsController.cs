using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

using ClaimPilot.API.Dtos;
using ClaimPilot.Application.Interfaces.Documents;
using ClaimPilot.Domain.Enums;

namespace ClaimPilot.API.Controllers;

[ApiController]
[Route("api/documents")]
[Authorize(Roles = "Adjuster,Supervisor,Director")]
public sealed class DocumentsController : ControllerBase
{
    private const int MaxPolicyNumberLength = 64;

    private readonly IDocumentIngestionService _ingestion;
    private readonly ILogger<DocumentsController>? _logger;

    public DocumentsController(
        IDocumentIngestionService ingestion,
        ILogger<DocumentsController>? logger = null)
    {
        _ingestion = ingestion;
        _logger = logger;
    }

    /// <summary>
    /// Ingests a policy wording file (pdf/md/docx), extracts text, chunks it
    /// structurally, prepares embeddings, and commits atomically with an audit record.
    /// Idempotent: re-uploading the same content skips existing chunks and backfills missing embeddings.
    /// </summary>
    [HttpPost("ingest")]
    [RequestSizeLimit(20_000_000)]
    [ProducesResponseType<IngestDocumentResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<IngestDocumentResponse>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<IngestDocumentResponse>(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<IngestDocumentResponse>> Ingest(
        [FromForm] string? policyNumber,
        [FromForm] int? version,
        [FromForm] DateTime? effectiveDate,
        IFormFile? file,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var correlationId = ResolveCorrelationId();
        var safeFileName = string.IsNullOrWhiteSpace(file?.FileName)
            ? string.Empty
            : Path.GetFileName(file.FileName.Trim());

        var trimmedPolicyNumber = policyNumber?.Trim() ?? string.Empty;
        if (trimmedPolicyNumber.Length == 0 || trimmedPolicyNumber.Length > MaxPolicyNumberLength)
        {
            return BadRequest(new IngestDocumentResponse(
                safeFileName, DocumentStatus.Failed, 0, 0,
                "Policy number must be between 1 and 64 characters.", correlationId));
        }

        if (!version.HasValue || version.Value < 0)
        {
            return BadRequest(new IngestDocumentResponse(
                safeFileName, DocumentStatus.Failed, 0, 0,
                "Wording version must be 0 or greater.", correlationId));
        }

        if (!effectiveDate.HasValue || effectiveDate.Value == default)
        {
            return BadRequest(new IngestDocumentResponse(
                safeFileName, DocumentStatus.Failed, 0, 0,
                "A valid effective date is required.", correlationId));
        }

        if (file is null || file.Length <= 0 || string.IsNullOrWhiteSpace(safeFileName))
        {
            return BadRequest(new IngestDocumentResponse(
                safeFileName, DocumentStatus.Failed, 0, 0,
                "A non-empty policy wording file is required.", correlationId));
        }

        var normalizedEffectiveDate = NormalizeEffectiveDate(effectiveDate.Value);
        var actorId = User?.Identity?.Name;

        try
        {
            await using var stream = file.OpenReadStream();
            var result = await _ingestion.IngestAsync(
                trimmedPolicyNumber,
                version.Value,
                normalizedEffectiveDate,
                safeFileName,
                file.ContentType ?? string.Empty,
                stream,
                actorId,
                correlationId,
                ct);

            var response = new IngestDocumentResponse(
                result.DocumentReference,
                result.Status,
                result.ChunksCreated,
                result.ChunksSkipped,
                result.Error,
                result.CorrelationId ?? correlationId);

            if (result.Status == DocumentStatus.Completed)
                return Ok(response);

            return result.FailureKind switch
            {
                IngestionFailureKind.InvalidInput => BadRequest(response),
                IngestionFailureKind.UnsupportedFileType or IngestionFailureKind.UnextractableDocument
                    => UnprocessableEntity(response),
                _ => UnprocessableEntity(response)
            };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex,
                "Unexpected error during document ingestion for {PolicyNumber} v{Version} ({File}, CorrelationId={CorrelationId})",
                trimmedPolicyNumber, version.Value, safeFileName, correlationId);

            return StatusCode(StatusCodes.Status500InternalServerError, new IngestDocumentResponse(
                safeFileName,
                DocumentStatus.Failed,
                0,
                0,
                "Document ingestion failed due to an internal error.",
                correlationId));
        }
    }

    private string ResolveCorrelationId()
    {
        var header = HttpContext?.Request?.Headers["X-Correlation-Id"].FirstOrDefault();
        if (!string.IsNullOrWhiteSpace(header))
            return header.Trim();

        if (!string.IsNullOrWhiteSpace(HttpContext?.TraceIdentifier))
            return HttpContext.TraceIdentifier;

        return Guid.NewGuid().ToString("N");
    }

    private static DateTime NormalizeEffectiveDate(DateTime value) => value.Kind switch
    {
        DateTimeKind.Utc => value,
        DateTimeKind.Local => value.ToUniversalTime(),
        _ => DateTime.SpecifyKind(value, DateTimeKind.Utc)
    };
}
