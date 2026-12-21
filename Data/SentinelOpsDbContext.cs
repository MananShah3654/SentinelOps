using Microsoft.EntityFrameworkCore;
using SentinelOps.Models;
namespace SentinelOps.Data;
public class SentinelOpsDbContext(
 DbContextOptions<SentinelOpsDbContext> options) : DbContext(options)
{
 public DbSet<Incident> Incidents => Set<Incident>();
}