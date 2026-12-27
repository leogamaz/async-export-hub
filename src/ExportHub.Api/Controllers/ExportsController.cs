using ExportHub.Api.Data;
using ExportHub.Api.Options;
using ExportHub.Contracts;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace ExportHub.Api.Controllers;

[ApiController]
[Route("api/v1/exports")]
public sealed class ExportsController(
    ExportJobRepository repository,
    IOptions<ExportStorageOptions> storageOptions) : ControllerBase
{
    [HttpPost]
    [ProducesResponseType<ExportJobResponse>(StatusCodes.Status202Accepted)]
    [ProducesResponseType<ExportJobResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> Create(
        [FromBody] CreateExportRequest request,
        [FromHeader(Name = "Idempotency-Key")] string? idempotencyHeader,
        CancellationToken ct)
    {
        var errors = ExportFilterValidator.Validate(request);
        if (errors.Count > 0)
        {
            return ValidationProblem(new ValidationProblemDetails(
                new Dictionary<string, string[]> { ["filters"] = errors.ToArray() }));
        }

        var idempotencyKey = string.IsNullOrWhiteSpace(idempotencyHeader)
            ? request.IdempotencyKey
            : idempotencyHeader;

        if (!string.IsNullOrWhiteSpace(idempotencyKey))
        {
            var existing = await repository.GetByIdempotencyKeyAsync(idempotencyKey.Trim(), ct);
            if (existing is not null)
            {
                return Ok(existing);
            }
        }

        var job = await repository.CreateJobWithOutboxAsync(request, idempotencyKey, ct);
        return AcceptedAtAction(nameof(GetById), new { id = job.Id }, job);
    }

    [HttpGet]
    [ProducesResponseType<ExportJobListResponse>(StatusCodes.Status200OK)]
    public async Task<ActionResult<ExportJobListResponse>> List(
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 20,
        CancellationToken ct = default)
    {
        var result = await repository.ListAsync(page, pageSize, ct);
        return Ok(result);
    }

    [HttpGet("{id:guid}")]
    [ProducesResponseType<ExportJobResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<ExportJobResponse>> GetById(Guid id, CancellationToken ct)
    {
        var job = await repository.GetByIdAsync(id, ct);
        return job is null ? NotFound() : Ok(job);
    }

    [HttpGet("{id:guid}/download")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Download(Guid id, CancellationToken ct)
    {
        var job = await repository.GetByIdAsync(id, ct);
        if (job is null) return NotFound();

        if (job.Status != ExportJobStatus.Completed || string.IsNullOrWhiteSpace(job.FilePath))
        {
            return Conflict(new { message = $"Export job is not ready for download (status: {job.Status})." });
        }

        var root = Path.GetFullPath(storageOptions.Value.RootPath);
        var fullPath = Path.GetFullPath(Path.Combine(root, job.FilePath));
        if (!fullPath.StartsWith(root, StringComparison.Ordinal) || !System.IO.File.Exists(fullPath))
        {
            return NotFound(new { message = "Export file was not found on storage." });
        }

        var contentType = job.Format == ExportFormat.Xlsx
            ? "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet"
            : "text/csv; charset=utf-8";

        var stream = System.IO.File.OpenRead(fullPath);
        return File(stream, contentType, Path.GetFileName(fullPath));
    }

    [HttpPost("{id:guid}/cancel")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Cancel(Guid id, CancellationToken ct)
    {
        var job = await repository.GetByIdAsync(id, ct);
        if (job is null) return NotFound();

        if (!ExportJobStateMachine.CanCancel(job.Status))
        {
            return Conflict(new { message = $"Job in status '{job.Status}' cannot be cancelled." });
        }

        var cancelled = await repository.CancelAsync(id, ct);
        if (!cancelled)
        {
            return Conflict(new { message = "Job state changed before cancellation completed." });
        }

        return Ok(await repository.GetByIdAsync(id, ct));
    }

    [HttpPost("{id:guid}/retry")]
    [ProducesResponseType<ExportJobResponse>(StatusCodes.Status202Accepted)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Retry(Guid id, CancellationToken ct)
    {
        var job = await repository.GetByIdAsync(id, ct);
        if (job is null) return NotFound();

        if (!ExportJobStateMachine.CanRetry(job.Status))
        {
            return Conflict(new { message = $"Job in status '{job.Status}' cannot be retried." });
        }

        var retried = await repository.RetryJobWithOutboxAsync(id, ct);
        if (!retried)
        {
            return Conflict(new { message = "Job state changed before retry was scheduled." });
        }

        var updated = await repository.GetByIdAsync(id, ct);
        return AcceptedAtAction(nameof(GetById), new { id }, updated);
    }
}
