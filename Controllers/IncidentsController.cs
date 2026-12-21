using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SentinelOps.Data;
using SentinelOps.Models;

namespace SentinelOps.Controllers;

[ApiController]
[Route("api/[controller]")]
public class IncidentsController(SentinelOpsDbContext db) : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> GetIncidents(
        CancellationToken ct)
    {
        var incidents = await db.Incidents
            .AsNoTracking()
            .OrderByDescending(x => x.CreatedAt)
            .ToListAsync(ct);

        return Ok(incidents);
    }

    [HttpPost]
    public async Task<IActionResult> CreateIncident(
        Incident incident,
        CancellationToken ct)
    {
        incident.Id = Guid.NewGuid();
        incident.CreatedAt = DateTime.UtcNow;
        incident.Status = "Open";

        db.Incidents.Add(incident);

        await db.SaveChangesAsync(ct);

        return StatusCode(201, incident);
    }

    [HttpGet("simulate-error")]
    public IActionResult SimulateError(IWebHostEnvironment environment)
    {
        if (!environment.IsDevelopment())
            return NotFound();

        throw new TimeoutException("Payment service database timeout.");
    }
}
