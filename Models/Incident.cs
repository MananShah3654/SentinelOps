using System.ComponentModel.DataAnnotations;

namespace SentinelOps.Models;

public class Incident
{
    public Guid Id { get; set; } = Guid.NewGuid();

    [Required(AllowEmptyStrings = false)]
    public string ServiceName { get; set; } = "";

    [Required(AllowEmptyStrings = false)]
    public string ErrorMessage { get; set; } = "";

    [AllowedValues("Low", "Medium", "High", "Critical")]
    public string Severity { get; set; } = "High";

    public string Status { get; set; } = "Open";

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}
