using Microsoft.AspNetCore.Mvc;
using SentinelOps.Models;
using System.Collections.Concurrent;

namespace SentinelOps.Controllers;

[ApiController]
[Route("[controller]")]
public class IncidentsController : ControllerBase
{
    private static readonly ConcurrentQueue<Incident> Incidents = new();

    [HttpGet]
    public IActionResult GetIncidents()
        => Ok(Incidents.ToArray());

    [HttpPost]
    public IActionResult CreateIncident(Incident incident)
    {
        incident.Id = Guid.NewGuid();
        incident.CreatedAt = DateTime.UtcNow;
        incident.Status = "Open";
        Incidents.Enqueue(incident);
        return StatusCode(201, incident);
    }

    [HttpGet("simulate-error")]
    public IActionResult SimulateError([FromServices] IWebHostEnvironment environment)
    {
        if (!environment.IsDevelopment())
            return NotFound();

        throw new TimeoutException("Payment service database timeout.");
    }
}
