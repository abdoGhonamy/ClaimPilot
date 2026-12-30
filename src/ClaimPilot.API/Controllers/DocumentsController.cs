using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

using ClaimPilot.API.Dtos;
using ClaimPilot.Domain.Enums;
using ClaimPilot.Domain.Exceptions;
using ClaimPilot.Application.Interfaces.Documents;

namespace ClaimPilot.API.Controllers;

[ApiController]
[Route("api/documents")]
[Authorize(Roles = "Adjuster,Supervisor,Director")]
public sealed class DocumentsController : ControllerBase
{
    private readonly IDocumentIngestionService _ingestion;

    public DocumentsController(IDocumentIngestionService ingestion) => _ingestion = ingestion;

    /// <summary>
    /// Ingests a policy wording file (pdf/md/docx), extracts text, chunks it
    /// structurally, embeds it with Ollama and stores chunk citations.
    /// Idempotent: re-uploading the same content skips existing chunks.
    /// </summary>
    [HttpPost("ingest")]
    [RequestSizeLimit(20_000_000)]
    [ProducesResponseType<IngestDocumentResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<IngestDocumentResponse>(StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<IngestDocumentResponse>> Ingest(
        [FromForm] string policyNumber,
        [FromForm] int version,
        [FromForm] DateTime effectiveDate,
        IFormFile file,
        CancellationToken ct)
    {
        var correlationId = ResolveCorrelationId();
        Response.Headers["X-Correlation-ID"] = correlationId;
        if (string.IsNullOrWhiteSpace(policyNumber) || policyNumber.Trim().Length > 64)
            throw new ValidationException("Policy number must contain 1 to 64 characters.");
        if (version < 0) throw new ValidationException("Version cannot be negative.");
        if (effectiveDate == default) throw new ValidationException("Effective date is required.");
        if (file is null || file.Length == 0) throw new ValidationException("A nonempty file is required.");

        await using var stream = file.OpenReadStream();
        var result = await _ingestion.IngestAsync(
            policyNumber.Trim(), version, effectiveDate, file.FileName, file.ContentType, stream,
            User.Identity?.Name ?? "system", correlationId, ct);

        var response = new IngestDocumentResponse(result.DocumentReference, result.Status,
            result.ChunksCreated, result.ChunksSkipped, result.Error, result.CorrelationId);
        return result.Status == DocumentStatus.Failed ? UnprocessableEntity(response) : Ok(response);
    }

    private string ResolveCorrelationId()
    {
        var incoming = Request.Headers["X-Correlation-ID"].FirstOrDefault()?.Trim();
        if (!string.IsNullOrEmpty(incoming) && incoming.Length <= 128 && incoming.All(ch => !char.IsControl(ch)))
            return incoming;
        return HttpContext.TraceIdentifier;
    }
}
