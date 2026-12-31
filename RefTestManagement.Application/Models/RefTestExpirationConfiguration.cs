using System.ComponentModel.DataAnnotations;

namespace Handball.Belgium.RefTestManagement.Application.Models;

/// <summary>
/// Configuration for the RefTest Expiration background service
/// </summary>
public class RefTestExpirationConfiguration : IValidatableObject
{
    /// <summary>
    /// How often to check for expired RefTests (in minutes)
    /// </summary>
    [Range(1, int.MaxValue)]
    public int ExpirationCheckIntervalMinutes { get; init; } = 5;
    
    /// <summary>
    /// Startup delay before the first expiration check (in seconds)
    /// </summary>
    [Range(0, int.MaxValue)]
    public int StartupDelaySeconds { get; init; } = 30;
    
    /// <summary>
    /// Default elapsed time to start from opening (d.hh:mm:ss). A stored deadline takes
    /// precedence. Legacy attempts use the later of creation and any scheduled opening.
    /// </summary>
    [Range(typeof(TimeSpan), "00:00:01", "3650.00:00:00")]
    public TimeSpan ExpirationIfNotStarted { get; init; } = TimeSpan.FromDays(7);

    /// <summary>Reject defaults that cannot be represented in a stored start window.</summary>
    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (ExpirationIfNotStarted.Ticks % TimeSpan.TicksPerSecond != 0)
            yield return new ValidationResult("ExpirationIfNotStarted must use whole seconds.",
                [nameof(ExpirationIfNotStarted)]);
    }
}
